// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static IResult PasswordResetForm(HttpResponse response)
    {
        var script = """
            const token = new URLSearchParams(location.hash.slice(1)).get('token');
            history.replaceState(null, '', location.pathname);
            const form = document.querySelector('form');
            const message = document.querySelector('[role="status"]');
            if (!token) { form.hidden = true; message.textContent = 'Open the link in your password reset email.'; }
            form.addEventListener('submit', async event => {
              event.preventDefault();
              const button = form.querySelector('button');
              button.disabled = true;
              try {
                const result = await fetch('/api/auth/reset', { method: 'POST', headers: {'Content-Type':'application/json'},
                  body: JSON.stringify({token, password: form.elements.password.value}) });
                if (!result.ok) { message.textContent = 'Reset failed. Check the password requirements or request a new link.'; return; }
                form.reset(); form.hidden = true; message.textContent = 'Password changed. Sign in using your new password.';
              } catch { message.textContent = 'Unable to reach the server. Please try again.'; }
              finally { button.disabled = false; }
            });
            """.ReplaceLineEndings("\n");
        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] = $"default-src 'none'; script-src 'sha256-{digest}'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        return Results.Content("""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>Reset Spacebar password</title>
            <main><h1>Reset your Spacebar password</h1><form><label>New password <input name="password" type="password" autocomplete="new-password" required maxlength="72"></label>
            <button>Change password</button></form><p role="status"></p></main>
            """ + "<script>" + script + "</script></html>", "text/html; charset=utf-8");
    }
}
