// SPDX-License-Identifier: AGPL-3.0-or-later
// Verbatim ports of Spacebar/assets/email_templates/{verify_email,password_reset_request,password_changed}.{html,txt}
// from the live checkout (line endings normalized to LF). The single deliberate change: each HTML
// <img src> carries the {instanceWordmark} placeholder instead of the hardcoded upstream branding
// URL; MailTemplates.Render resolves it from client_logo, then general_image, then that same URL.
// The raw string literals sit at column 0 because raw-string indentation rules would otherwise
// force re-indenting every embedded line away from the asset files.
using System.Text.RegularExpressions;

namespace Spacebar.Server;

internal enum MailType { VerifyEmail, ResetPassword, ChangePassword }

/// <summary>The template placeholders of src/util/util/email/index.ts doReplacements, minus the
/// login-location ip/location fields (no MailType of this server renders them).</summary>
internal sealed record MailTemplateValues(string? InstanceName, string? Username, string? Discriminator, string UserId,
    string? Email, string? ActionUrl, string? ClientLogo, string? GeneralImage);

internal readonly record struct RenderedMail(string Subject, string Text, string? Html);

internal static class MailTemplates
{
    /// <summary>The upstream branding logo the ported templates shipped with.</summary>
    internal const string BrandingWordmark = "https://raw.githubusercontent.com/spacebarchat/spacebarchat/master/branding/svg/Spacebar__Logo-Blue.svg";

    private static readonly Regex Title = new("<title>(.*)</title>", RegexOptions.CultureInvariant);

    internal const string VerifyEmailHtml = """
<!doctype html>
<html lang="en">
	<head>
		<meta charset="UTF-8" />
		<meta http-equiv="X-UA-Compatible" content="IE=edge" />
		<meta name="viewport" content="width=device-width, initial-scale=1.0" />
		<meta http-equiv="Content-Type" content="text/html charset=UTF-8" />
		<title>Verify Email Address for {instanceName}</title>

		<style>
			* {
				font-size: 16px;
				line-height: 24px;
				font-family: Arial, Helvetica, sans-serif;
			}
			p {
				color: white;
			}
			.ExternalClass {
				width: 100%;
			}
		</style>
	</head>
	<body>
		<div style="background-color: #202225">
			<img
				src="{instanceWordmark}"
				alt="Branding"
				style="
					width: 100%;
					max-width: 200px;
					margin: 0 auto;
					display: block;
					padding: 20px;
				"
			/>
			<div
				style="
					width: 100%;
					max-width: 500px;
					margin: 0 auto;
					padding: 40px 50px;
					background-color: #32353b;
					border-radius: 5px;
				"
			>
				<p
					style="
						font-weight: 600;
						font-size: 20px;
						letter-spacing: 0.27px;
						line-height: 24px;
					"
				>
					Hey {userUsername},
				</p>
				<p>
					Thanks for registering for an account on {instanceName}!
					Before we get started, we just need to confirm that this is
					you. Click below to verify your email address:
				</p>
				<div>
					<div
						style="
							text-align: center;
							justify-content: center;
							padding-bottom: 10px;
						"
					>
						<a
							class="btn"
							href="{actionUrl}"
							target="_blank"
							style="
								font-size: 15px;
								border: none;
								text-decoration: none;
								color: white;
								cursor: pointer;
								padding: 15px 19px;
								background-color: #ff5f00;
								border-radius: 5px;
							"
							>Verify Email</a
						>
					</div>
					<hr />
					<div style="text-align: center">
						<p>
							Alternatively, you can directly paste this link into
							your browser:
						</p>
						<a
							href="{actionUrl}"
							target="_blank"
							style="word-wrap: break-word"
							>{actionUrl}</a
						>
					</div>
				</div>
			</div>
		</div>
	</body>
</html>
""";

    internal const string VerifyEmailText = """
Hey {userUsername},

Thanks for registering an account on {instanceName}!
Before we get started, we just need to confirm that this is
you. Click below to verify your email address:

Verify Email: {actionUrl}
""";

    internal const string PasswordResetRequestHtml = """
<!doctype html>
<html lang="en">
	<head>
		<meta charset="UTF-8" />
		<meta http-equiv="X-UA-Compatible" content="IE=edge" />
		<meta name="viewport" content="width=device-width, initial-scale=1.0" />
		<meta http-equiv="Content-Type" content="text/html charset=UTF-8" />
		<title>Password Reset Request for {instanceName}</title>

		<style>
			* {
				font-size: 16px;
				line-height: 24px;
				font-family: Arial, Helvetica, sans-serif;
			}

			p {
				color: white;
			}

			.ExternalClass {
				width: 100%;
			}
		</style>
	</head>

	<body>
		<div style="background-color: #202225">
			<img
				src="{instanceWordmark}"
				alt="Branding"
				style="
					width: 100%;
					max-width: 200px;
					margin: 0 auto;
					display: block;
					padding: 20px;
				"
			/>
			<div
				style="
					width: 100%;
					max-width: 500px;
					margin: 0 auto;
					padding: 40px 50px;
					background-color: #32353b;
					border-radius: 5px;
				"
			>
				<p
					style="
						font-weight: 600;
						font-size: 20px;
						letter-spacing: 0.27px;
						line-height: 24px;
					"
				>
					Hey {userUsername},
				</p>
				<p>
					Your {instanceName} password can be reset by clicking the
					button below. If you did not request a new password, please
					ignore this email.
				</p>
				<div>
					<div
						style="
							text-align: center;
							justify-content: center;
							padding-bottom: 10px;
						"
					>
						<a
							href="{actionUrl}"
							target="_blank"
							style="
								font-size: 15px;
								border: none;
								text-decoration: none;
								color: white;
								cursor: pointer;
								padding: 15px 19px;
								background-color: #ff5f00;
								border-radius: 5px;
							"
							>Reset Password</a
						>
					</div>
					<hr />
					<div style="text-align: center">
						<p>
							Alternatively, you can directly paste this link into
							your browser:
						</p>
						<a
							href="{actionUrl}"
							target="_blank"
							style="word-wrap: break-word"
							>{actionUrl}</a
						>
					</div>
				</div>
			</div>
		</div>
	</body>
</html>
""";

    internal const string PasswordResetRequestText = """
Hey {userUsername},

Your {instanceName} password can be reset by clicking the
link below. If you did not request a new password, please
ignore this email.

Reset Password: {actionUrl}
""";

    internal const string PasswordChangedHtml = """
<!doctype html>
<html lang="en">
	<head>
		<meta charset="UTF-8" />
		<meta http-equiv="X-UA-Compatible" content="IE=edge" />
		<meta name="viewport" content="width=device-width, initial-scale=1.0" />
		<meta http-equiv="Content-Type" content="text/html charset=UTF-8" />
		<title>{instanceName} Password Changed</title>

		<style>
			* {
				font-size: 16px;
				line-height: 24px;
				font-family: Arial, Helvetica, sans-serif;
			}
			p {
				color: white;
			}
			.ExternalClass {
				width: 100%;
			}
		</style>
	</head>
	<body>
		<div style="background-color: #202225">
			<img
				src="{instanceWordmark}"
				alt="Branding"
				style="
					width: 100%;
					max-width: 200px;
					margin: 0 auto;
					display: block;
					padding: 20px;
				"
			/>
			<div
				style="
					width: 100%;
					max-width: 500px;
					margin: 0 auto;
					padding: 40px 50px;
					background-color: #32353b;
					border-radius: 5px;
				"
			>
				<p
					style="
						font-weight: 600;
						font-size: 20px;
						letter-spacing: 0.27px;
						line-height: 24px;
					"
				>
					Hey {userUsername},
				</p>
				<p>Your {instanceName} password has been changed.</p>
				<p>
					If this wasn't done by you, please immediately reset the
					password to your {instanceName} account.
				</p>
			</div>
		</div>
	</body>
</html>
""";

    internal const string PasswordChangedText = """
Hey {userUsername},

Your {instanceName} password has been changed.

If this wasn't done by you, please immediately reset the
password to your {instanceName} account.
""";


    // Upstream skips falsy replacement values and leaves the placeholder text standing
    // (src/util/util/email/index.ts doReplacements); ported as-is so a missing field never
    // invents content. Values are substituted raw, exactly like String.replaceAll upstream.
    internal static RenderedMail Render(MailType type, MailTemplateValues values)
    {
        var wordmark = FirstSet(values.ClientLogo, values.GeneralImage) ?? BrandingWordmark;
        (string Placeholder, string? Value)[] pairs =
        [
            ("{instanceWordmark}", wordmark),
            ("{instanceName}", values.InstanceName),
            ("{userUsername}", values.Username),
            ("{userDiscriminator}", values.Discriminator),
            ("{userId}", values.UserId),
            ("{userEmail}", values.Email),
            ("{actionUrl}", values.ActionUrl),
        ];
        string Fill(string template)
        {
            foreach (var (placeholder, value) in pairs)
                if (!string.IsNullOrEmpty(value)) template = template.Replace(placeholder, value);
            return template;
        }
        var (htmlTemplate, textTemplate) = type switch
        {
            MailType.VerifyEmail => (VerifyEmailHtml, VerifyEmailText),
            MailType.ResetPassword => (PasswordResetRequestHtml, PasswordResetRequestText),
            _ => (PasswordChangedHtml, PasswordChangedText),
        };
        var html = Fill(htmlTemplate);
        var match = Title.Match(html);
        // The subject is the rendered HTML's <title>, empty when there is none (upstream `|| ""`).
        return new(match.Success ? match.Groups[1].Value : string.Empty, Fill(textTemplate), html);
    }

    private static string? FirstSet(string? first, string? second) =>
        !string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;
}
