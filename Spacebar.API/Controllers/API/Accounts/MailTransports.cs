// SPDX-License-Identifier: AGPL-3.0-or-later
// The four upstream email providers (src/util/util/email/clients/{SMTPEmailClient,SendGridEmailClient,
// MailGunEmailClient,MailJetEmailClient}.ts), ported to what the platform ships: SmtpClient for the
// STARTTLS/plaintext SMTP modes, a minimal TcpClient+SslStream conversation for implicit TLS
// (email_smtp_secure=true -- which .NET's SmtpClient cannot do), and HttpClient for the three HTTP
// APIs. Every provider endpoint is overridable (email_mailgun_url, email_mailjet_url,
// email_sendgrid_url) so contract tests can point them at a local listener; an override may only be
// plaintext http for a loopback host, https otherwise. Provider credentials never leave the process
// except toward the configured provider endpoint.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    /// <summary>One deliverable message: the rendered template parts plus the envelope recipient.</summary>
    internal abstract class MailTransport
    {
        internal abstract Task DeliverAsync(string to, RenderedMail mail, CancellationToken ct);
    }

    internal enum SmtpMode { PlainText, StartTls, ImplicitTls }

    /// <summary>
    /// SMTP delivery. STARTTLS and plaintext (loopback-only relays, enforced by AccountMailer.Open)
    /// go through SmtpClient exactly as before; implicit TLS is a hand-rolled EHLO/AUTH/MAIL/RCPT/DATA
    /// conversation because SmtpClient has no port-465-style mode. Per-operation socket timeout 15s;
    /// a failed conversation surfaces as the usual 503 "Account SMTP delivery".
    /// </summary>
    internal sealed class SmtpTransport(string host, int port, SmtpMode mode, bool allowInvalidCertificate, NetworkCredential? credentials, MailAddress sender) : MailTransport
    {
        internal override Task DeliverAsync(string to, RenderedMail mail, CancellationToken ct) =>
            mode == SmtpMode.ImplicitTls ? DeliverImplicitlyTlsAsync(to, mail, ct) : DeliverViaSmtpClientAsync(to, mail, ct);

        private async Task DeliverViaSmtpClientAsync(string to, RenderedMail mail, CancellationToken ct)
        {
            using var smtp = new SmtpClient(host, port) { EnableSsl = mode == SmtpMode.StartTls, UseDefaultCredentials = false, DeliveryMethod = SmtpDeliveryMethod.Network, Credentials = credentials };
            using var message = BuildMessage(sender, to, mail);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await smtp.SendMailAsync(message, timeout.Token); }
            catch (SmtpException) { throw Unavailable("Account SMTP delivery"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable("Account SMTP delivery"); }
        }

        // The legacy single-part shape existing Send(email, subject, body) callers have always gotten;
        // a template render adds the text/html alternative views instead (upstream sends both).
        internal static MailMessage BuildMessage(MailAddress from, string to, RenderedMail mail)
        {
            var message = new MailMessage(from, new MailAddress(to)) { Subject = mail.Subject, SubjectEncoding = Encoding.UTF8 };
            if (mail.Html is null)
            {
                message.Body = mail.Text;
                message.BodyEncoding = Encoding.UTF8;
                message.IsBodyHtml = false;
            }
            else
            {
                message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(mail.Text, Encoding.UTF8, "text/plain"));
                message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(mail.Html, Encoding.UTF8, "text/html"));
            }
            return message;
        }

        private async Task DeliverImplicitlyTlsAsync(string to, RenderedMail mail, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(host, port, timeout.Token);
                using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    // Escape hatch for self-signed relays; off by default so a real server's certificate is validated.
                    RemoteCertificateValidationCallback = allowInvalidCertificate ? (_, _, _, _) => true : null
                }, timeout.Token);
                ssl.ReadTimeout = 15_000;
                ssl.WriteTimeout = 15_000;
                using var reader = new StreamReader(ssl, Encoding.UTF8, false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(ssl, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
                Conversation(reader, writer, to, mail);
            }
            catch (SmtpProtocolException) { throw Unavailable("Account SMTP delivery"); }
            catch (IOException) { throw Unavailable("Account SMTP delivery"); } // TLS handshake, certificates, read/write timeouts
            catch (SocketException) { throw Unavailable("Account SMTP delivery"); }
            catch (AuthenticationException) { throw Unavailable("Account SMTP delivery"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable("Account SMTP delivery"); }
        }

        private sealed class SmtpProtocolException(string reason) : Exception(reason);

        private void Conversation(StreamReader reader, StreamWriter writer, string to, RenderedMail mail)
        {
            Expect(ReadReply(reader), "220", "the SMTP greeting");
            writer.WriteLine("EHLO spacebar");
            var ehlo = ReadReply(reader);
            var capabilities = new List<string>();
            if (ehlo[0].StartsWith("250", StringComparison.Ordinal))
                for (int i = 1; i < ehlo.Length; i++) capabilities.Add(ehlo[i][4..]);
            else
            {
                writer.WriteLine("HELO spacebar");
                Expect(ReadReply(reader), "250", "the HELO response");
            }
            if (credentials is not null)
            {
                var advertisement = capabilities.FirstOrDefault(c => c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));
                if (advertisement is null) throw new SmtpProtocolException("The SMTP server does not advertise AUTH.");
                var mechanisms = advertisement["AUTH".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (mechanisms.Any(m => m.Equals("PLAIN", StringComparison.OrdinalIgnoreCase)))
                {
                    writer.WriteLine("AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + credentials.UserName + "\0" + credentials.Password)));
                    Expect(ReadReply(reader), "235", "SMTP authentication");
                }
                else if (mechanisms.Any(m => m.Equals("LOGIN", StringComparison.OrdinalIgnoreCase)))
                {
                    writer.WriteLine("AUTH LOGIN");
                    Expect(ReadReply(reader), "334", "the SMTP authentication challenge");
                    writer.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.UserName)));
                    Expect(ReadReply(reader), "334", "the SMTP authentication challenge");
                    writer.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Password)));
                    Expect(ReadReply(reader), "235", "SMTP authentication");
                }
                else throw new SmtpProtocolException("The SMTP server does not advertise AUTH PLAIN or AUTH LOGIN.");
            }
            Expect(Command(writer, reader, $"MAIL FROM:<{sender.Address}>"), "250", "the MAIL FROM response");
            Expect(Command(writer, reader, $"RCPT TO:<{to}>"), "250", "the RCPT TO response");
            writer.WriteLine("DATA");
            Expect(ReadReply(reader), "354", "the DATA response");
            foreach (var header in Headers(to, mail)) writer.WriteLine(header);
            writer.WriteLine();
            WritePart(writer, mail);
            writer.WriteLine(".");
            Expect(ReadReply(reader), "250", "the message acceptance");
            writer.WriteLine("QUIT"); // Best effort; the message is already accepted.
        }

        private IEnumerable<string> Headers(string to, RenderedMail mail)
        {
            yield return "From: " + sender.ToString();
            yield return "To: " + to;
            var subject = mail.Subject;
            yield return "Subject: " + (subject.All(c => c < 128) ? subject : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(subject)) + "?=");
            yield return "MIME-Version: 1.0";
            if (mail.Html is null) yield return "Content-Type: text/plain; charset=utf-8";
            else yield return $"Content-Type: multipart/alternative; boundary=\"{Boundary}\"";
        }

        private string Boundary { get; } = "----=_Spacebar_" + Guid.NewGuid().ToString("N");

        private void WritePart(StreamWriter writer, RenderedMail mail)
        {
            if (mail.Html is null)
            {
                writer.WriteLine("Content-Transfer-Encoding: 8bit");
                writer.WriteLine();
                WriteLines(writer, mail.Text);
                return;
            }
            foreach (var (part, type) in new[] { (mail.Text, "text/plain"), (mail.Html!, "text/html") })
            {
                writer.WriteLine($"--{Boundary}");
                writer.WriteLine($"Content-Type: {type}; charset=utf-8");
                writer.WriteLine("Content-Transfer-Encoding: 8bit");
                writer.WriteLine();
                WriteLines(writer, part);
            }
            writer.WriteLine($"--{Boundary}--");
        }

        // RFC 5321 dot-stuffing: a line beginning with '.' gets another '.' prepended.
        private static void WriteLines(StreamWriter writer, string text)
        {
            foreach (var line in text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
                writer.WriteLine(line.StartsWith('.', StringComparison.Ordinal) ? "." + line : line);
        }

        private static void Expect(string[] reply, string code, string step)
        {
            if (!reply[0].StartsWith(code, StringComparison.Ordinal))
                throw new SmtpProtocolException($"The SMTP server rejected {step}: {reply[0]}");
        }

        private static string[] Command(StreamWriter writer, StreamReader reader, string line)
        {
            writer.WriteLine(line);
            return ReadReply(reader);
        }

        // One reply: every line up to and including the first whose fourth character is a space
        // (RFC 5321 multiline replies use '-' continuations).
        private static string[] ReadReply(StreamReader reader)
        {
            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                lines.Add(line);
                if (line.Length >= 4 && line[3] == ' ') break;
            }
            if (lines.Count == 0 || lines[^1].Length < 4 || lines[^1][3] != ' ')
                throw new SmtpProtocolException("The SMTP server closed the connection mid-reply.");
            return lines.ToArray();
        }
    }

    /// <summary>Mailgun's messages API: form-encoded POST /v3/{domain}/messages, basic auth
    /// (username defaults to "api", password is the apiKey). European endpoints by default.</summary>
    internal sealed class MailgunTransport(Uri baseUrl, string username, string apiKey, string domain, string from) : MailTransport
    {
        internal override async Task DeliverAsync(string to, RenderedMail mail, CancellationToken ct)
        {
            var form = new Dictionary<string, string> { ["from"] = from, ["to"] = to, ["subject"] = mail.Subject, ["text"] = mail.Text };
            if (mail.Html is not null) form["html"] = mail.Html;
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl, $"/v3/{Uri.EscapeDataString(domain)}/messages"))
            {
                Content = new FormUrlEncodedContent(form)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + apiKey)));
            await PostAsync(request, "Mailgun", ct);
        }
    }

    /// <summary>Mailjet v3.1 send: JSON Messages[] with basic auth apiKey:apiSecret, From.Name the
    /// instance name (src/util/util/email/clients/MailJetEmailClient.ts).</summary>
    internal sealed class MailjetTransport(Uri baseUrl, string apiKey, string apiSecret, string from, string instanceName) : MailTransport
    {
        internal override async Task DeliverAsync(string to, RenderedMail mail, CancellationToken ct)
        {
            var message = new Dictionary<string, object?>
            {
                ["From"] = new { Email = from, Name = instanceName },
                ["To"] = new[] { new { Email = to } },
                ["Subject"] = mail.Subject,
                ["TextPart"] = mail.Text
            };
            // A null HTMLPart would go on the wire as JSON null; omit the part instead.
            if (mail.Html is not null) message["HTMLPart"] = mail.Html;
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { Messages = new[] { message } }), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(apiKey + ":" + apiSecret)));
            await PostAsync(request, "Mailjet", ct);
        }
    }

    /// <summary>SendGrid v3 mail send: Bearer apiKey, personalizations/content JSON
    /// (src/util/util/email/clients/SendGridEmailClient.ts).</summary>
    internal sealed class SendGridTransport(Uri baseUrl, string apiKey, string from) : MailTransport
    {
        internal override async Task DeliverAsync(string to, RenderedMail mail, CancellationToken ct)
        {
            var content = new List<Dictionary<string, string>> { new() { ["type"] = "text/plain", ["value"] = mail.Text } };
            if (mail.Html is not null) content.Add(new() { ["type"] = "text/html", ["value"] = mail.Html });
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    personalizations = new[] { new { to = new[] { new { email = to } } } },
                    from = new { email = from },
                    subject = mail.Subject,
                    content
                }), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            await PostAsync(request, "SendGrid", ct);
        }
    }

    // An operator override must stay trustworthy: absolute, https, or plaintext http for loopback
    // listeners only (the contract tests' capture servers), never with user info, query or fragment.
    internal static Uri EndpointUrl(string? configured, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback)) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0) throw Unavailable("Account email endpoint");
        return url;
    }

    private static readonly HttpClient MailHttp = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private static async Task PostAsync(HttpRequestMessage request, string provider, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await MailHttp.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) throw Unavailable("Account " + provider + " delivery");
        }
        catch (HttpRequestException) { throw Unavailable("Account " + provider + " delivery"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable("Account " + provider + " delivery"); }
    }
}