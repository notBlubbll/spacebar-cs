// SPDX-License-Identifier: AGPL-3.0-or-later
// The account mailer: provider switch on email_provider (upstream src/util/util/email/index.ts --
// smtp | sendgrid | mailgun | mailjet), keeping the historical 503 "Account email delivery" for an
// unconfigured or unknown provider. Open() validates everything up front and builds the transport
// (Accounts/MailTransports.cs); the legacy plain-text Send(email, subject, body, ct) keeps its exact
// shape for every existing caller, and the template-backed Send(MailType, ...) overload renders the
// ported upstream templates (Accounts/MailTemplates.cs) for flows as their owners adopt them.
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private sealed record AccountMailer(MailAddress Sender, MailTransport Transport, string InstanceName, string? ClientLogo, string? GeneralImage, Uri Origin)
    {
        internal static async Task<AccountMailer> Open(SqlConnection db, SqlTransaction? tx, IConfiguration config, CancellationToken ct)
        {
            // The key list is a fixed whitelist, so this is one plain read of those rows on the
            // caller's connection (and transaction, when the caller holds one). NULL values are
            // dropped, matching the reader's IsDBNull check.
            string[] keys = ["email_provider", "email_senderAddress", "general_correspondenceEmail",
                "email_smtp_host", "email_smtp_port", "email_smtp_secure", "email_smtp_starttls", "email_smtp_username", "email_smtp_password", "email_smtp_allowInvalidCertificate",
                "email_mailgun_username", "email_mailgun_apiKey", "email_mailgun_domain", "email_mailgun_isEuropean", "email_mailgun_url",
                "email_mailjet_apiKey", "email_mailjet_apiSecret", "email_mailjet_url",
                "email_sendgrid_apiKey", "email_sendgrid_url",
                "general_instanceName", "client_logo", "general_image"];
            List<(string Key, string? Value)> entries;
            await using (var ef = EfAccountReads.Bound(db, tx))
                entries = await EfAccountReads.ConfigValues(ef, keys, ct);
            var persisted = new Dictionary<string, string?>();
            foreach (var (key, raw) in entries)
            {
                if (raw is null) continue;
                var value = JsonSerializer.Deserialize<JsonElement>(raw);
                if (value.ValueKind != JsonValueKind.Null) persisted[key] = value.ToString();
            }
            string? Setting(string key) => config["Spacebar:" + key.Replace('_', ':')] ?? persisted.GetValueOrDefault(key);
            bool Boolean(string key, bool fallback) => Setting(key) is string value ? bool.Parse(value) : fallback;
            var originText = config["Spacebar:Email:ActionOrigin"] ?? config["Spacebar:PublicOrigin"] ?? "http://localhost:3001";
            if (!Uri.TryCreate(originText, UriKind.Absolute, out var origin) || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
                (origin.Scheme != "https" && !(origin.Scheme == "http" && origin.IsLoopback))) throw Unavailable("Account email configuration");
            var from = Setting("email_senderAddress") ?? Setting("general_correspondenceEmail");
            var sender = MailAddress.TryCreate(from, out var address) ? address : null;
            var instanceName = Setting("general_instanceName") ?? "Spacebar Instance";
            var clientLogo = Setting("client_logo");
            var generalImage = Setting("general_image");
            switch (Setting("email_provider")?.Trim().ToLowerInvariant())
            {
                case "smtp":
                {
                    var host = Setting("email_smtp_host");
                    if (sender is null || string.IsNullOrWhiteSpace(host)) throw Unavailable("Account SMTP configuration");
                    var secure = Boolean("email_smtp_secure", false);
                    var tls = Boolean("email_smtp_starttls", true);
                    // Permit explicit plaintext only for a local relay. Never downgrade TLS or send credentials in cleartext.
                    var loopback = IPAddress.TryParse(host, out var ipAddress) && IPAddress.IsLoopback(ipAddress);
                    if (!secure && !tls && !loopback) throw Unavailable("Secure SMTP");
                    var username = Setting("email_smtp_username");
                    var password = Setting("email_smtp_password");
                    if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password) || (!secure && !tls && !string.IsNullOrEmpty(username)))
                        throw Unavailable("Secure SMTP credentials");
                    var port = 587;
                    if (Setting("email_smtp_port") is string portText &&
                        (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
                        throw Unavailable("Account email configuration");
                    var mode = secure ? SmtpMode.ImplicitTls : tls ? SmtpMode.StartTls : SmtpMode.PlainText;
                    var credentials = string.IsNullOrEmpty(username) ? null : new NetworkCredential(username, password);
                    return new(sender, new SmtpTransport(host, port, mode, Boolean("email_smtp_allowInvalidCertificate", false), credentials, sender),
                        instanceName, clientLogo, generalImage, origin);
                }
                case "mailgun":
                {
                    if (sender is null) throw Unavailable("Account email configuration");
                    var apiKey = Setting("email_mailgun_apiKey");
                    var domain = Setting("email_mailgun_domain");
                    if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(domain)) throw Unavailable("Account Mailgun configuration");
                    var baseUrl = EndpointUrl(Setting("email_mailgun_url"), Boolean("email_mailgun_isEuropean", true) ? "https://api.eu.mailgun.net" : "https://api.mailgun.net");
                    var username = Setting("email_mailgun_username") is { Length: > 0 } configured ? configured : "api";
                    return new(sender, new MailgunTransport(baseUrl, username, apiKey!, domain, from!), instanceName, clientLogo, generalImage, origin);
                }
                case "mailjet":
                {
                    if (sender is null) throw Unavailable("Account email configuration");
                    var apiKey = Setting("email_mailjet_apiKey");
                    var apiSecret = Setting("email_mailjet_apiSecret");
                    if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(apiSecret)) throw Unavailable("Account Mailjet configuration");
                    var baseUrl = EndpointUrl(Setting("email_mailjet_url"), "https://api.mailjet.com/v3.1/send");
                    return new(sender, new MailjetTransport(baseUrl, apiKey!, apiSecret!, from!, instanceName), instanceName, clientLogo, generalImage, origin);
                }
                case "sendgrid":
                {
                    if (sender is null) throw Unavailable("Account email configuration");
                    var apiKey = Setting("email_sendgrid_apiKey");
                    if (string.IsNullOrEmpty(apiKey)) throw Unavailable("Account SendGrid configuration");
                    var baseUrl = EndpointUrl(Setting("email_sendgrid_url"), "https://api.sendgrid.com/v3/mail/send");
                    return new(sender, new SendGridTransport(baseUrl, apiKey!, from!), instanceName, clientLogo, generalImage, origin);
                }
                default: throw Unavailable("Account email delivery");
            }
        }

        // The historical plain-text shape every existing caller compiles against (AccountRecovery.cs,
        // Authentication.cs, BackupCodes.cs, EmailPhoneVerification.cs, UserEndpoints.cs and
        // Community/AdminUsersAndConfig.cs's AdminResetMail): one text part, no alternatives.
        internal Task Send(string email, string subject, string body, CancellationToken ct) =>
            Transport.DeliverAsync(email, new RenderedMail(subject, body, null), ct);

        /// <summary>
        /// Template-backed delivery, mirroring upstream's Email.sendMail: the ported template pair is
        /// rendered, the subject comes from the HTML title, and both parts go out together. actionUrl
        /// stays null for ChangePassword exactly as upstream does (no link in that email).
        /// </summary>
        internal Task Send(MailType type, string email, string username, string? discriminator, long userId, string? actionUrl, CancellationToken ct) =>
            Transport.DeliverAsync(email, MailTemplates.Render(type, new MailTemplateValues(InstanceName, username, discriminator,
                userId.ToString(CultureInfo.InvariantCulture), email, actionUrl, ClientLogo, GeneralImage)), ct);
    }
}