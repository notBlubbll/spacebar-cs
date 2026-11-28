// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private sealed record AccountMailer(string Host, int Port, bool StartTls, string From, NetworkCredential? Credentials, Uri Origin)
    {
        internal static async Task<AccountMailer> Open(SqlConnection db, SqlTransaction? tx, IConfiguration config, CancellationToken ct)
        {
            await using var command = AccountSql.Command(db, """
                SELECT [key],[value] FROM dbo.config WHERE [key] IN (N'email_provider',N'email_senderAddress',N'general_correspondenceEmail',
                    N'email_smtp_host',N'email_smtp_port',N'email_smtp_secure',N'email_smtp_starttls',N'email_smtp_username',N'email_smtp_password');
                """, tx);
            var persisted = new Dictionary<string, string?>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    if (reader.IsDBNull(1)) continue;
                    var value = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
                    if (value.ValueKind != JsonValueKind.Null) persisted[reader.GetString(0)] = value.ToString();
                }
            string? Setting(string key) => config["Spacebar:" + key.Replace('_', ':')] ?? persisted.GetValueOrDefault(key);
            bool Boolean(string key, bool fallback) => Setting(key) is string value ? bool.Parse(value) : fallback;
            if (!string.Equals(Setting("email_provider"), "smtp", StringComparison.OrdinalIgnoreCase)) throw Unavailable("Account email delivery");
            var host = Setting("email_smtp_host");
            var from = Setting("email_senderAddress") ?? Setting("general_correspondenceEmail");
            if (string.IsNullOrWhiteSpace(host) || !MailAddress.TryCreate(from, out _)) throw Unavailable("Account SMTP configuration");
            if (Boolean("email_smtp_secure", false)) throw Unavailable("Implicit TLS SMTP (configure STARTTLS instead)");
            var tls = Boolean("email_smtp_starttls", true);
            // Permit explicit plaintext only for a local relay. Never downgrade TLS or send credentials in cleartext.
            var loopback = IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
            if (!tls && !loopback) throw Unavailable("Secure SMTP");
            var username = Setting("email_smtp_username");
            var password = Setting("email_smtp_password");
            if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password) || (!tls && !string.IsNullOrEmpty(username))) throw Unavailable("Secure SMTP credentials");
            var port = Setting("email_smtp_port") is string portText ? int.Parse(portText, System.Globalization.CultureInfo.InvariantCulture) : 587;
            var originText = config["Spacebar:Email:ActionOrigin"] ?? config["Spacebar:PublicOrigin"] ?? "http://localhost:3001";
            if (!Uri.TryCreate(originText, UriKind.Absolute, out var origin) || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
                (origin.Scheme != "https" && !(origin.Scheme == "http" && origin.IsLoopback)) || port is < 1 or > 65535) throw Unavailable("Account email configuration");
            return new(host, port, tls, from!, string.IsNullOrEmpty(username) ? null : new NetworkCredential(username, password), origin);
        }

        internal async Task Send(string email, string subject, string body, CancellationToken ct)
        {
            using var smtp = new SmtpClient(Host, Port) { EnableSsl = StartTls, UseDefaultCredentials = false, DeliveryMethod = SmtpDeliveryMethod.Network, Credentials = Credentials };
            using var message = new MailMessage(From, email, subject, body) { SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8, IsBodyHtml = false };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await smtp.SendMailAsync(message, timeout.Token); }
            catch (SmtpException) { throw Unavailable("Account SMTP delivery"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable("Account SMTP delivery"); }
        }
    }
}
