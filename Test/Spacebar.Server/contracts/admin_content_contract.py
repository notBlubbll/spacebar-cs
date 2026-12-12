"""Admin content contract: official communications, publishing and the help centre, run end-to-end
against a new, disposable SQL Server LocalDB instance and a freshly-started native host, the same
way admin_automod_contract.py and admin_users_config_contract.py drive theirs.

It creates content through the admin routes and reads it back through the public pages:

  A. Official communications (OPERATOR only)
     /api/admin/announcements                 GET, POST   + DELETE /{id}, PATCH /official
     /api/admin/conversations                 GET         + GET, POST /{userId}
     ... and shows an announcement is delivered to its recipient as a DM from the official account.
  B. Publishing (OPERATOR only)
     /api/admin/blog/categories               GET, POST, PATCH (reorder), PATCH /{id}, DELETE /{id}
     /api/admin/blog/posts                    GET, POST, GET /{id}, PATCH /{id}, DELETE /{id}
     /api/admin/changelogs                    GET, POST, GET /{id}, PATCH /{id}, DELETE /{id}
     /api/admin/site/images                   POST
     /api/admin/site/preview                  POST
     public: /blog, /blog/feed.atom, /blog/category/{slug}, /blog/{slug}
  C. Help centre (OPERATOR only)
     /api/admin/help/categories               GET, POST, PATCH (reorder), PATCH /{id}, DELETE /{id}
     /api/admin/help/sections                 POST, PATCH (reorder), PATCH /{id}, DELETE /{id}
     /api/admin/help/articles                 POST, PATCH (reorder), GET /{id}, PATCH /{id}, DELETE /{id}
     public: /support, /support/search, /support/categories/{slug}, /support/articles/{slug},
             POST /support/articles/{slug}/vote
  plus the rights gate (every admin family refuses a non-operator with 403).

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/admin_content_contract.py
"""

import argparse
import base64
from contextlib import contextmanager
import http.cookies
import json
import os
from pathlib import Path
import re
import socket
import struct
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import HTTPRedirectHandler, Request, build_opener, urlopen
from uuid import uuid4
import zlib


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"

# Rights bitfield, matching discord-oss src/util/util/Rights.ts: OPERATOR is bit 0 and is the only
# right these three admin families consult.
OPERATOR = 1 << 0


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


class _NoRedirect(HTTPRedirectHandler):
    """Surface the 303 itself. urllib would follow it and drop Location and Set-Cookie."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise HTTPError(req.full_url, code, msg, headers, fp)


def http(origin, method, path, token=None, body=None, raw=False, headers=None, follow=True):
    """One request. Returns (status, parsed-JSON-or-None, headers). raw returns text/bytes for pages."""
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {}), **(headers or {})})
    open_request = urlopen if follow else build_opener(_NoRedirect).open
    try:
        response = open_request(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        if raw:
            return response.status, payload, response.headers
        parsed = json.loads(payload) if payload and "application/json" in response.headers.get("Content-Type", "") else None
        return response.status, parsed, response.headers


def api(origin, method, path, token=None, body=None, expected=200):
    """An /api/v9 call that must answer with the expected status. Returns the parsed body."""
    status, result, _ = http(origin, method, "/api/v9" + path, token, body)
    assert status == expected, (method, path, status, result)
    return result


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            # EF Core's one-time model build is CPU-bound; the host warms it up during startup, so
            # readiness genuinely waits on it rather than racing a tighter deadline.
            deadline = time.monotonic() + 180
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with urlopen(origin + "/readyz", timeout=2) as response:
                        if response.status == 200:
                            ready = True
                            break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            if not ready:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def sql(datasource, query):
    """Run a statement and return the value of a single SELECT, whitespace-trimmed."""
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def png(width=2, height=2):
    """A minimal valid PNG (one IDAT, one row filter byte + RGBA pixels), built locally for the upload test."""
    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)
    raw = b"".join(b"\x00" + b"\xff\x58\x65\xf2" * width for _ in range(height))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")


# File-path branding fixtures: real files under Spacebar:Branding:Directory. The outside file
# proves a value that escapes that directory is never served.
BRAND_ICON = png(3, 3)
BRAND_WORDMARK = b'<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"></svg>'
OUTSIDE_BRAND = b"outside-branding"


def wait_for(predicate, timeout=90.0):
    """Poll until the delivery worker has done its job. The worker ticks every 5 seconds (and on demand)."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.25)
    return predicate()


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        result = api(origin, method, path, token, body, expected)
        checks += 1
        return result

    def page(method, path, expected=200, headers=None):
        nonlocal checks
        status, payload, response_headers = http(origin, method, path, None, None, raw=True, headers=headers)
        assert status == expected, (method, path, status, payload[:200])
        checks += 1
        return payload, response_headers

    def register(label):
        name = "Aac" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        result = call("POST", "/auth/register", body={"username": name, "password": password, "date_of_birth": "1990-01-01",
                                                       "consent": True, "email": name.lower() + "@example.org"})
        return result["token"], name

    def whoami(token):
        return int(call("GET", "/auth/whoami", token)["id"])

    admin_token, admin_name = register("Admin")
    admin_id = whoami(admin_token)
    reader_token, reader_name = register("Reader")
    reader_id = whoami(reader_token)
    outsider_token, _ = register("Outsider")
    outsider_id = whoami(outsider_token)
    third_token, _ = register("Third")
    third_id = whoami(third_token)

    # --- rights gate: every admin family refuses a plain (non-operator) user ------------------
    # Before OPERATOR is granted, even the future admin is refused: proves the gate is on the right,
    # not on who the caller happens to be.
    denied = [("GET", "/admin/announcements"), ("POST", "/admin/announcements"), ("GET", "/admin/conversations"),
              ("GET", f"/admin/conversations/{reader_id}"), ("POST", f"/admin/conversations/{reader_id}"),
              ("GET", "/admin/blog/categories"), ("POST", "/admin/blog/posts"), ("GET", "/admin/blog/posts"),
              ("GET", "/admin/changelogs"), ("POST", "/admin/site/preview"), ("POST", "/admin/site/images"),
              ("GET", "/admin/help/categories"), ("POST", "/admin/help/articles"), ("PATCH", "/admin/help/categories")]
    for method, path in denied:
        status, body, _ = http(origin, method, "/api/v9" + path, outsider_token, {} if method != "GET" else None)
        assert status == 403 and body == {"code": 50013, "message": "Missing Permissions"}, (method, path, status, body)
        checks += 1
    call("GET", "/admin/announcements", admin_token, expected=403)
    # No HTTP path grants OPERATOR; seed it directly (admin_automod_contract.py does the same).
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {admin_id};")

    # =====================================================================
    # B. Publishing -- blog categories
    # =====================================================================
    assert call("GET", "/admin/blog/categories", admin_token) == []
    news = call("POST", "/admin/blog/categories", admin_token, {"name": "News", "description": "What is happening"}, expected=201)
    assert news["slug"] == "news" and news["posts"] == 0 and news["position"] == 0, news
    assert news["id"] and news["created_at"] and news["description"] == "What is happening", news
    engineering = call("POST", "/admin/blog/categories", admin_token, {"name": "Engineering", "slug": "behind-the-scenes"}, expected=201)
    assert engineering["slug"] == "behind-the-scenes" and engineering["position"] == 1, engineering
    # A slug that is not a slug is refused; a duplicate is refused.
    # Upstream slugifies first; only a slug that collapses to empty is invalid.
    call("POST", "/admin/blog/categories", admin_token, {"name": "X", "slug": "!!!"}, expected=400)
    call("POST", "/admin/blog/categories", admin_token, {"name": "Again", "slug": "news"}, expected=400)
    call("POST", "/admin/blog/categories", admin_token, {"name": "   "}, expected=400)

    # PATCH / (reorder): Engineering moves to the front.
    reordered = call("PATCH", "/admin/blog/categories", admin_token, {"ids": [engineering["id"], news["id"]]})
    assert [c["slug"] for c in reordered] == ["behind-the-scenes", "news"] and reordered[0]["position"] == 0, reordered
    assert [c["position"] for c in call("GET", "/admin/blog/categories", admin_token)] == [0, 1]
    call("PATCH", "/admin/blog/categories", admin_token, {"ids": []}, expected=400)

    # PATCH /{id}: rename, re-slug, describe. DELETE later, after the posts exist.
    renamed = call("PATCH", f"/admin/blog/categories/{news['id']}", admin_token, {"name": "News & Updates", "slug": "updates", "description": "Renamed"})
    assert renamed["name"] == "News & Updates" and renamed["slug"] == "updates" and renamed["description"] == "Renamed", renamed
    call("PATCH", f"/admin/blog/categories/{news['id']}", admin_token, {"slug": "behind-the-scenes"}, expected=400)
    call("PATCH", "/admin/blog/categories/999999999999999999", admin_token, {"name": "Nope"}, expected=404)

    # =====================================================================
    # B. Publishing -- blog posts
    # =====================================================================
    assert call("GET", "/admin/blog/posts", admin_token) == {"total": 0, "posts": []}
    body_markdown = ("Welcome to {instance}. This post has **bold** text, a [link](https://example.org/a) "
                     "and some `code`.\n\n## Getting started\n\n- first\n- second\n\n<script>alert(1)</script>")
    draft = call("POST", "/admin/blog/posts", admin_token, {"title": "Draft post", "body": body_markdown, "category_id": news["id"]}, expected=201)
    assert draft["slug"] == "draft-post" and draft["published"] is False and draft["published_at"] is None, draft
    assert draft["body"] == body_markdown and draft["category_id"] == news["id"] and draft["url"] == "/blog/draft-post", draft
    published = call("POST", "/admin/blog/posts", admin_token,
                     {"title": "Hello World", "body": "# Hi\n\nA **published** post about {instance}.\n\n## Details\n\nMore.", "excerpt": "A short summary",
                      "category_id": news["id"], "author_name": "The Team", "published": True, "featured": True}, expected=201)
    assert published["published"] is True and published["published_at"] and published["featured"] is True, published
    call("POST", "/admin/blog/posts", admin_token, {"title": "Bad category", "category_id": "999999999999999999"}, expected=400)
    call("POST", "/admin/blog/posts", admin_token, {"title": "Bad cover", "cover_image": "not-a-file.png"}, expected=400)
    call("POST", "/admin/blog/posts", admin_token, {"title": "   "}, expected=400)

    listing = call("GET", "/admin/blog/posts", admin_token)
    assert listing["total"] == 2 and [p["slug"] for p in listing["posts"]] == ["hello-world", "draft-post"], listing
    assert all("body" not in p for p in listing["posts"]), "listing must not include bodies"
    assert call("GET", "/admin/blog/posts?limit=1&offset=1", admin_token)["posts"][0]["slug"] == "draft-post"
    single = call("GET", f"/admin/blog/posts/{published['id']}", admin_token)
    assert single["body"].startswith("# Hi") and single["author_name"] == "The Team", single
    call("GET", "/admin/blog/posts/999999999999999999", admin_token, expected=404)

    # PATCH /{id}: publish the draft, then edit it.
    edited = call("PATCH", f"/admin/blog/posts/{draft['id']}", admin_token, {"published": True, "slug": "welcome-everyone", "title": "Welcome everyone"})
    assert edited["published"] is True and edited["published_at"] is not None, edited
    assert edited["slug"] == "welcome-everyone" and edited["title"] == "Welcome everyone", edited
    call("PATCH", f"/admin/blog/posts/{draft['id']}", admin_token, {"slug": "hello-world"}, expected=400)
    call("PATCH", f"/admin/blog/posts/{draft['id']}", admin_token, {"title": "  "}, expected=400)
    call("PATCH", f"/admin/blog/posts/{draft['id']}", admin_token, {"category_id": "999999999999999999"}, expected=400)

    # =====================================================================
    # B. Publishing -- changelogs
    # =====================================================================
    assert call("GET", "/admin/changelogs", admin_token) == []
    change = call("POST", "/admin/changelogs", admin_token, {"title": "New features", "body": "- one\n- two", "date": "2026-11-12"}, expected=201)
    assert change["date"] == "2026-11-12" and change["published"] is False and change["show_on_startup"] is True, change
    assert change["scheduled"] is False and change["image"] is None and change["youtube_video_id"] is None, change
    video = call("POST", "/admin/changelogs", admin_token, {"title": "Video note", "youtube_video_id": "https://youtu.be/dQw4w9WgXcQ", "published": True}, expected=201)
    assert video["youtube_video_id"] == "dQw4w9WgXcQ" and video["published"] is True, video
    call("POST", "/admin/changelogs", admin_token, {"title": "Bad date", "date": "2026-13-45"}, expected=400)
    call("POST", "/admin/changelogs", admin_token, {"title": "Bad date", "date": "2026-02-30"}, expected=400)
    call("POST", "/admin/changelogs", admin_token, {"title": "Bad video", "youtube_video_id": "nope"}, expected=400)
    call("POST", "/admin/changelogs", admin_token, {"title": "Both", "image": "0123456789abcdef0123456789abcdef.png",
                                                     "youtube_video_id": "dQw4w9WgXcQ"}, expected=400)
    assert len(call("GET", "/admin/changelogs", admin_token)) == 2
    assert call("GET", f"/admin/changelogs/{change['id']}", admin_token)["title"] == "New features"
    call("GET", "/admin/changelogs/999999999999999999", admin_token, expected=404)
    updated = call("PATCH", f"/admin/changelogs/{change['id']}", admin_token, {"published": True, "show_on_startup": False, "body": "- changed"})
    assert updated["published"] is True and updated["show_on_startup"] is False and updated["body"] == "- changed", updated
    call("PATCH", f"/admin/changelogs/{change['id']}", admin_token, {"youtube_video_id": "dQw4w9WgXcQ"})
    # Setting both an image and a video through two edits is still refused on the second one.
    call("PATCH", f"/admin/changelogs/{change['id']}", admin_token, {"image": "0123456789abcdef0123456789abcdef.png"}, expected=400)
    call("DELETE", f"/admin/changelogs/{change['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/changelogs/{change['id']}", admin_token, expected=404)
    assert [c["title"] for c in call("GET", "/admin/changelogs", admin_token)] == ["Video note"]

    # =====================================================================
    # B. Publishing -- site images + Markdown preview
    # =====================================================================
    preview = call("POST", "/admin/site/preview", admin_token, {"markdown": "# Title\n\nSome **bold** and <b>raw</b> [x](https://example.org).\n\n```js\nlet a;\n```"})
    assert "<h2 id=\"title\">Title</h2>" in preview["html"] and "<strong>bold</strong>" in preview["html"], preview
    # Markdown.ts escapeMarkup emits numeric entities, not named ones.
    assert "&#60;b&#62;raw&#60;/b&#62;" in preview["html"], "raw HTML must be escaped"
    # Markdown.ts fence body is body.join("\n"), with no trailing newline.
    assert "<pre><code class=\"language-js\">let a;</code></pre>" in preview["html"], preview
    assert "rel=\"nofollow noopener noreferrer\"" in preview["html"] and "<mark>" not in preview["html"], preview
    call("POST", "/admin/site/preview", admin_token, {"markdown": 5}, expected=400)
    image = call("POST", "/admin/site/images", admin_token,
                 {"image": "data:image/png;base64," + base64.b64encode(png()).decode()}, expected=201)
    assert re.fullmatch(r"[0-9a-f]{32}\.png", image["id"]) and image["url"].endswith("/site-images/" + image["id"]), image
    call("POST", "/admin/site/images", admin_token, {"image": "data:image/png;base64,!!!!"}, expected=400)
    call("POST", "/admin/site/images", admin_token, {"image": "not a data uri"}, expected=400)
    # A mislabelled payload (declared PNG, really plain text) is refused by sniffing the bytes.
    call("POST", "/admin/site/images", admin_token, {"image": "data:image/png;base64," + base64.b64encode(b"plain text").decode()}, expected=400)
    # The uploaded image is accepted as a cover and an icon.
    covered = call("PATCH", f"/admin/blog/posts/{published['id']}", admin_token, {"cover_image": image["id"]})
    assert covered["cover_image"] == image["id"] and covered["cover_image_url"] == image["url"], covered

    # =====================================================================
    # B. Public blog pages read the admin-authored content back
    # =====================================================================
    home, headers = page("GET", "/blog")
    html = home.decode()
    assert headers.get("Content-Type", "").startswith("text/html") and headers.get("Cache-Control") == "no-cache", dict(headers)
    assert 'href="/blog/hello-world"' in html and 'href="/blog/welcome-everyone"' in html, "both published posts are listed"
    assert "draft-post" not in html, "the draft slug no longer exists"
    assert "<strong>published</strong>" not in html and "Hello World" in html and "A short summary" in html, "featured card shows excerpt"
    assert 'rel="alternate" type="application/atom+xml"' in html and 'href="/blog/feed.atom"' in html, "feed link present"
    assert "<script>alert(1)</script>" not in html, "raw script tag never appears in the listing"
    assert "News &#38; Updates" in html and 'href="/blog/category/updates"' in html, "category menu"

    post_html = page("GET", "/blog/hello-world")[0].decode()
    assert 'id="post-title"' in post_html and "<strong>published</strong>" in post_html, "Markdown rendered"

    # The renderer shifts Markdown headings: # -> h2, ## -> h3 (same as the preview endpoint).
    assert '<h3 id="details">Details</h3>' in post_html, "heading ids"
    assert 'href="/blog/category/updates"' in post_html and "The Team" in post_html, post_html
    assert image["url"] in post_html, "cover image URL rendered"
    welcome_html = page("GET", "/blog/welcome-everyone")[0].decode()
    assert "<strong>bold</strong>" in welcome_html and "&#60;script&#62;alert(1)&#60;/script&#62;" in welcome_html, welcome_html
    assert "https://example.org/a" in welcome_html and 'rel="nofollow noopener noreferrer"' in welcome_html, welcome_html
    assert "Spacebar Check" in welcome_html, "{instance} is replaced by the instance name"
    page("GET", "/blog/does-not-exist", expected=404)
    page("GET", "/blog/Not%20A%20Slug", expected=404)

    category_html = page("GET", "/blog/category/updates")[0].decode()
    assert 'href="/blog/hello-world"' in category_html and "Renamed" in category_html and 'href="/blog/category/behind-the-scenes"' in category_html, category_html
    page("GET", "/blog/category/missing", expected=404)
    empty_category = page("GET", "/blog/category/behind-the-scenes")[0].decode()
    assert "Nothing has been posted here yet" in empty_category, empty_category

    search_html = page("GET", "/blog?q=hello")[0].decode()
    assert 'href="/blog/hello-world"' in search_html and 'href="/blog/welcome-everyone"' not in search_html, search_html
    assert "1 post about" in search_html, search_html
    assert "No posts match" in page("GET", "/blog?q=zzzznope")[0].decode()
    assert "Type a word or two" in page("GET", "/blog?q=%20")[0].decode(), "a blank query is the empty search page"

    feed, feed_headers = page("GET", "/blog/feed.atom")
    atom = feed.decode()
    assert feed_headers.get("Content-Type", "").startswith("application/atom+xml") and feed_headers.get("Cache-Control") == "public, max-age=300", dict(feed_headers)
    assert atom.startswith("<?xml") and 'xmlns="http://www.w3.org/2005/Atom"' in atom and "<feed" in atom, atom[:200]
    assert atom.count("<entry>") == 2 and "<title>Hello World</title>" in atom and '<content type="html">' in atom, atom
    assert "<summary>A short summary</summary>" in atom and "<name>The Team</name>" in atom, atom
    assert "&#60;h3 id=&#34;details&#34;&#62;Details&#60;/h3&#62;" in atom, atom  # rendered HTML, numeric XML escapes (# shifts to h2, ## to h3)

    # Deleting a category keeps its posts but clears their category (upstream ON DELETE SET NULL).
    call("DELETE", f"/admin/blog/categories/{news['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/blog/categories/{news['id']}", admin_token, expected=404)
    orphan = call("GET", f"/admin/blog/posts/{published['id']}", admin_token)
    assert orphan["category_id"] is None and orphan["title"] == "Hello World", orphan
    assert [c["slug"] for c in call("GET", "/admin/blog/categories", admin_token)] == ["behind-the-scenes"]
    page("GET", "/blog/category/updates", expected=404)
    call("DELETE", f"/admin/blog/posts/{published['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/blog/posts/{published['id']}", admin_token, expected=404)
    assert call("GET", "/admin/blog/posts", admin_token)["total"] == 1
    page("GET", "/blog/hello-world", expected=404)

    # =====================================================================
    # C. Help centre -- categories, sections, articles
    # =====================================================================
    assert call("GET", "/admin/help/categories", admin_token) == []
    accounts = call("POST", "/admin/help/categories", admin_token, {"name": "Account", "description": "Your account", "icon": "\U0001f464"}, expected=201)
    assert accounts["slug"] == "account" and accounts["position"] == 0 and accounts["icon"] == "\U0001f464", accounts
    assert accounts["url"] == "/support/categories/account" and accounts["icon_image"] is None, accounts
    billing = call("POST", "/admin/help/categories", admin_token, {"name": "Billing", "slug": "billing", "icon_image": image["id"]}, expected=201)
    assert billing["icon_image"] == image["id"] and billing["icon_image_url"] == image["url"], billing
    call("POST", "/admin/help/categories", admin_token, {"name": "Bad", "icon_image": "nope.png"}, expected=400)
    call("POST", "/admin/help/categories", admin_token, {"name": "Dup", "slug": "account"}, expected=400)

    # Sections.
    call("POST", "/admin/help/sections", admin_token, {"category_id": "999999999999999999", "name": "Nope"}, expected=400)
    signing_in = call("POST", "/admin/help/sections", admin_token, {"category_id": accounts["id"], "name": "Signing in"}, expected=201)
    assert signing_in["category_id"] == accounts["id"] and signing_in["position"] == 0, signing_in
    profile = call("POST", "/admin/help/sections", admin_token, {"category_id": accounts["id"], "name": "Your profile"}, expected=201)
    billing_section = call("POST", "/admin/help/sections", admin_token, {"category_id": billing["id"], "name": "Payments"}, expected=201)
    assert profile["position"] == 1, profile

    # Articles.
    call("POST", "/admin/help/articles", admin_token, {"section_id": "999999999999999999", "title": "Nope"}, expected=400)
    article_body = "Sign in with your {instance} username.\n\n## If you forgot\n\nUse the reset link."
    password_article = call("POST", "/admin/help/articles", admin_token,
                            {"section_id": signing_in["id"], "title": "Resetting your password", "body": article_body, "published": True, "promoted": True}, expected=201)
    assert password_article["slug"] == "resetting-your-password" and password_article["published"] is True and password_article["promoted"] is True, password_article
    assert password_article["body"] == article_body and password_article["url"] == "/support/articles/resetting-your-password", password_article
    avatar_article = call("POST", "/admin/help/articles", admin_token, {"section_id": signing_in["id"], "title": "Changing your avatar", "body": "Upload a picture."}, expected=201)
    assert avatar_article["published"] is False and avatar_article["position"] == 1, avatar_article
    draft_profile = call("POST", "/admin/help/articles", admin_token, {"section_id": profile["id"], "title": "Profile draft", "body": "Hidden."}, expected=201)
    call("POST", "/admin/help/articles", admin_token, {"section_id": signing_in["id"], "title": "Dup", "slug": "resetting-your-password"}, expected=400)

    # The tree: categories -> sections -> article summaries (no bodies).
    tree = call("GET", "/admin/help/categories", admin_token)
    assert [c["slug"] for c in tree] == ["account", "billing"], tree
    account_node = tree[0]
    assert [s["name"] for s in account_node["sections"]] == ["Signing in", "Your profile"], account_node
    assert [a["slug"] for a in account_node["sections"][0]["articles"]] == ["resetting-your-password", "changing-your-avatar"], account_node
    assert all("body" not in a for s in account_node["sections"] for a in s["articles"]), "tree omits bodies"
    billing_node = tree[1]
    assert [s["name"] for s in billing_node["sections"]] == ["Payments"] and billing_node["sections"][0]["articles"] == [], "a section with no articles"

    # PATCH /articles (reorder within a section): the draft moves to the front.
    reordered_articles = call("PATCH", "/admin/help/articles", admin_token, {"ids": [avatar_article["id"], password_article["id"]]})
    signing_in_node = next(s for s in next(c for c in reordered_articles if c["slug"] == "account")["sections"] if s["name"] == "Signing in")
    assert [a["slug"] for a in signing_in_node["articles"]] == ["changing-your-avatar", "resetting-your-password"], signing_in_node
    call("PATCH", "/admin/help/articles", admin_token, {"ids": ["999999999999999999"]}, expected=400)
    call("PATCH", "/admin/help/sections", admin_token, {"ids": ["999999999999999999"]}, expected=400)

    # PATCH /sections (reorder within one category).
    reordered_sections = call("PATCH", "/admin/help/sections", admin_token, {"ids": [profile["id"], signing_in["id"]]})
    account_node = next(c for c in reordered_sections if c["slug"] == "account")
    assert [s["name"] for s in account_node["sections"]] == ["Your profile", "Signing in"], account_node
    # Unlisted sections (billing's) are untouched by a reorder scoped to another category.
    assert next(c for c in reordered_sections if c["slug"] == "billing")["sections"][0]["name"] == "Payments"

    # PATCH /sections/{id}: rename and move to another category (the moved section goes last there).
    moved = call("PATCH", f"/admin/help/sections/{profile['id']}", admin_token, {"name": "Profiles", "category_id": billing["id"]})
    assert moved["name"] == "Profiles" and moved["category_id"] == billing["id"] and moved["position"] == 1, moved
    call("PATCH", f"/admin/help/sections/{profile['id']}", admin_token, {"category_id": "999999999999999999"}, expected=400)
    call("PATCH", "/admin/help/sections/999999999999999999", admin_token, {"name": "X"}, expected=404)
    call("PATCH", f"/admin/help/sections/{profile['id']}", admin_token, {"name": "  "}, expected=400)

    # PATCH /articles/{id} + GET /{id}: publish the moved draft in its new section, re-slug it.
    assert call("GET", f"/admin/help/articles/{draft_profile['id']}", admin_token)["published"] is False
    published_profile = call("PATCH", f"/admin/help/articles/{draft_profile['id']}", admin_token, {"published": True, "slug": "edit-profile"})
    assert published_profile["published"] is True and published_profile["slug"] == "edit-profile", published_profile
    assert published_profile["body"] == "Hidden.", published_profile
    call("PATCH", f"/admin/help/articles/{draft_profile['id']}", admin_token, {"slug": "changing-your-avatar"}, expected=400)
    call("PATCH", f"/admin/help/articles/{draft_profile['id']}", admin_token, {"section_id": "999999999999999999"}, expected=400)
    call("PATCH", f"/admin/help/articles/{draft_profile['id']}", admin_token, {"title": " "}, expected=400)
    call("GET", "/admin/help/articles/999999999999999999", admin_token, expected=404)

    # PATCH /categories (reorder) + PATCH /categories/{id} (rename, icon).
    flipped = call("PATCH", "/admin/help/categories", admin_token, {"ids": [billing["id"], accounts["id"]]})
    assert [c["slug"] for c in flipped] == ["billing", "account"] and flipped[0]["position"] == 0, flipped
    icon_changed = call("PATCH", f"/admin/help/categories/{accounts['id']}", admin_token, {"name": "Accounts", "icon": "\U0001f511", "icon_image": image["id"]})
    assert icon_changed["name"] == "Accounts" and icon_changed["icon"] == "\U0001f511" and icon_changed["icon_image"] == image["id"], icon_changed
    call("PATCH", f"/admin/help/categories/{accounts['id']}", admin_token, {"name": " "}, expected=400)
    call("PATCH", "/admin/help/categories/999999999999999999", admin_token, {"name": "X"}, expected=404)

    # =====================================================================
    # C. Public help pages read the content back
    # =====================================================================
    support, support_headers = page("GET", "/support")
    support_html = support.decode()
    assert support_headers.get("Cache-Control") == "no-cache", dict(support_headers)
    # The Accounts card counts published articles only; the avatar article is still a draft.
    assert 'href="/support/categories/account"' in support_html and "Accounts" in support_html and "1 article" in support_html, support_html
    assert 'href="/support/categories/billing"' in support_html and "1 article" in support_html, support_html
    assert 'href="/support/articles/resetting-your-password"' in support_html and "Popular articles" in support_html, support_html
    # The home page lists only promoted articles. edit-profile is published but not promoted, so it
    # is absent here; its category page and the cross-category related rule are checked below.
    assert "changing-your-avatar" not in support_html, "draft articles are not listed"

    category_page = page("GET", "/support/categories/account")[0].decode()
    assert 'href="/support/articles/resetting-your-password"' in category_page and 'href="/support/articles/changing-your-avatar"' not in category_page, category_page
    assert 'id="section-' in category_page and "Signing in" in category_page and "★" in category_page, category_page
    page("GET", "/support/categories/missing", expected=404)

    article_page = page("GET", "/support/articles/resetting-your-password")[0].decode()
    assert "Sign in with your" in article_page and 'id="feedback"' in article_page and 'action="/support/articles/resetting-your-password/vote"' in article_page, article_page
    assert '<h3 id="if-you-forgot">If you forgot</h3>' in article_page and "Articles in this section" in article_page, article_page
    # supportArticlePage: related articles are published articles in this category's other sections,
    # then promoted articles from any category. edit-profile's section now lives in Billing and the
    # article is not promoted, so it is not related to this Account article.
    assert 'href="/support/articles/edit-profile"' not in article_page, "another category is not related unless promoted"
    assert "Related articles" not in article_page, "Account has no other published articles"
    # The promoted password article fills the related list on the Billing article (across categories).
    profile_page = page("GET", "/support/articles/edit-profile")[0].decode()
    assert "Hidden." in profile_page and "Related articles" in profile_page and 'href="/support/articles/resetting-your-password"' in profile_page, profile_page
    billing_page = page("GET", "/support/categories/billing")[0].decode()
    assert 'href="/support/articles/edit-profile"' in billing_page and "Profiles" in billing_page, billing_page
    page("GET", "/support/articles/changing-your-avatar", expected=404)  # still a draft
    page("GET", "/support/articles/missing", expected=404)

    search_page = page("GET", "/support/search?q=password")[0].decode()
    assert 'href="/support/articles/resetting-your-password"' in search_page and "1 result for" in search_page, search_page
    # highlight() marks the query in the article body, not the title. "password" matches the title only,
    # so the snippet is the plain body (with {instance} filled in) and has no <mark>.
    assert "Sign in with your Spacebar Check username. If you forgot" in search_page and "<mark>" not in search_page, search_page
    assert "<mark>forgot</mark>" in page("GET", "/support/search?q=forgot")[0].decode()
    assert "No articles match" in page("GET", "/support/search?q=zzzznope")[0].decode()
    assert "Type a word" in page("GET", "/support/search")[0].decode()

    # Vote: a first vote counts and sets the cookie; a repeat with the cookie does not.
    before = sql(datasource, f"SELECT helpful_yes FROM dbo.help_articles WHERE id = {password_article['id']};")
    status, _, vote_headers = http(origin, "POST", "/support/articles/resetting-your-password/vote?helpful=yes", None, {}, raw=True, follow=False)
    assert status == 303 and vote_headers.get("Location") == "/support/articles/resetting-your-password#feedback", (status, dict(vote_headers))
    checks += 1
    # The vote cookie is set on the 303. Following the redirect would hide it.
    set_cookie = vote_headers.get_all("Set-Cookie") or []
    assert any(c.startswith("help_votes=") for c in set_cookie), set_cookie
    assert sql(datasource, f"SELECT helpful_yes FROM dbo.help_articles WHERE id = {password_article['id']};") == str(int(before) + 1)
    # Re-voting with the cookie must not count again.
    cookie = next(c for c in set_cookie if c.startswith("help_votes=")).split(";")[0]
    http(origin, "POST", "/support/articles/resetting-your-password/vote?helpful=no", None, {}, raw=True, headers={"Cookie": cookie})
    checks += 1
    assert sql(datasource, f"SELECT helpful_no FROM dbo.help_articles WHERE id = {password_article['id']};") == "0"
    # A "no" vote from a browser without the cookie counts. Don't follow the 303: urllib would
    # re-GET and drop the query, so the vote would never be recorded.
    http(origin, "POST", "/support/articles/resetting-your-password/vote?helpful=no", None, {}, raw=True, follow=False)
    checks += 1
    assert sql(datasource, f"SELECT helpful_no FROM dbo.help_articles WHERE id = {password_article['id']};") == "1"
    # An unknown article is a plain-text 404; a missing helpful value is ignored but still redirects.
    status, payload, _ = http(origin, "POST", "/support/articles/missing/vote?helpful=yes", None, {}, raw=True)
    assert status == 404 and b"doesn't exist" in payload, (status, payload)
    checks += 1
    http(origin, "POST", "/support/articles/resetting-your-password/vote", None, {}, raw=True)
    checks += 1
    # The count shows on the page once a vote exists.
    # One yes and one no: the line is helpful_yes out of the total, not the number of votes cast.
    assert "1 out of 2 found this helpful" in page("GET", "/support/articles/resetting-your-password")[0].decode()

    # =====================================================================
    # C. Deletes (a category takes its sections and articles with it)
    # =====================================================================
    # Billing now holds the moved section "Profiles" (with the published edit-profile article) and
    # "Payments" (empty). Deleting the category removes all of them.
    call("DELETE", "/admin/help/sections/999999999999999999", admin_token, expected=404)
    call("DELETE", f"/admin/help/articles/{draft_profile['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/help/articles/{draft_profile['id']}", admin_token, expected=404)
    # Deleting a section removes its articles (cascade), not the category.
    call("DELETE", f"/admin/help/sections/{billing_section['id']}", admin_token, expected=204)
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.help_sections WHERE id = {billing_section['id']};") == "0"
    tree = call("GET", "/admin/help/categories", admin_token)
    billing_node = next(c for c in tree if c["slug"] == "billing")
    assert [s["name"] for s in billing_node["sections"]] == ["Profiles"], billing_node
    call("DELETE", f"/admin/help/categories/{billing['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/help/categories/{billing['id']}", admin_token, expected=404)
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.help_sections WHERE category_id = {billing['id']};") == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.help_categories;") == "1"
    page("GET", "/support/categories/billing", expected=404)

    # =====================================================================
    # A. Official communications -- announcements
    # =====================================================================
    listed = call("GET", "/admin/announcements", admin_token)
    assert listed["announcements"] == [] and listed["limits"] == {"total_attachment_bytes": 10 * 1024 * 1024, "max_selected_recipients": 100}, listed
    official = listed["official"]
    assert official["username"] == "official" and official["id"] and official["global_name"], official
    official_id = int(official["id"])
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.users WHERE id = {official_id} AND username = N'official' AND system = 1 AND bot = 0 AND email IS NULL;") == "1"
    # The account is created with {"hash": null}. JSON_VALUE returns SQL NULL for a JSON null,
    # which sqlcmd prints as the literal NULL, so an empty string would be the wrong shape.
    assert sql(datasource, f"SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id = {official_id};") == "NULL", "no password hash"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.sessions WHERE user_id = {official_id};") == "0", "the official account has no session"

    # Validation.
    call("POST", "/admin/announcements", admin_token, {"body": "   ", "audience": "everyone"}, expected=400)
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "nonsense"}, expected=400)
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "selected"}, expected=400)  # selected needs recipients
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "everyone", "recipient_ids": [str(reader_id)]}, expected=400)
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "selected", "recipient_ids": [str(reader_id), str(reader_id)]}, expected=400)
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "selected", "recipient_ids": ["123"]}, expected=400)  # not a real user
    call("POST", "/admin/announcements", admin_token, {"body": "hi", "audience": "selected", "recipient_ids": ["not-an-id"]}, expected=400)
    call("POST", "/admin/announcements", admin_token, {"body": "x" * 4001, "audience": "everyone"}, expected=400)
    assert call("GET", "/admin/announcements", admin_token)["announcements"] == [], "nothing was queued by rejected requests"

    # Selected audience: exactly one recipient, delivered as a DM from the official account.
    selected = call("POST", "/admin/announcements", admin_token,
                    {"body": "Hello *selected* reader", "audience": "selected", "recipient_ids": [str(reader_id)]}, expected=201)
    assert selected["audience"] == "selected" and selected["recipient_count"] == 1 and selected["durable"] is True, selected
    assert selected["sent_by"] == str(admin_id) and selected["delivery"]["queued"] == 1, selected

    def delivered_count():
        # announcement ids arrive as JSON strings; SQL Server will not implicitly convert
        # nvarchar to bigint, so the comparison has to be typed.
        return sql(datasource, f"""
            SELECT COUNT(*) FROM dbo.announcement_deliveries
            WHERE announcement_id = CONVERT(bigint, '{selected['id']}') AND user_id = {reader_id} AND status = 'delivered';
            """)
    assert wait_for(delivered_count) == "1", "the announcement is delivered to its recipient"
    dm = json.loads(sql(datasource, f"""
        SELECT (SELECT m.id, m.content, m.author_id, m.channel_id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        FROM dbo.announcement_deliveries d JOIN dbo.messages m ON m.id = d.message_id
        WHERE d.announcement_id = {selected['id']} AND d.user_id = {reader_id};
        """))
    assert dm["content"] == "Hello *selected* reader" and dm["author_id"] == official_id, dm
    channel_id = int(dm["channel_id"])
    assert sql(datasource, f"SELECT type FROM dbo.channels WHERE id = {channel_id};") == "1", "a 1:1 DM channel"
    recipients = sql(datasource, f"SELECT user_id, closed FROM dbo.recipients WHERE channel_id = {channel_id} ORDER BY user_id;")
    assert str(official_id) in recipients and str(reader_id) in recipients, recipients
    assert sql(datasource, f"""
        SELECT COUNT(*) FROM dbo.announcement_messages WHERE announcement_id = {selected['id']} AND message_id = {dm['id']}
          AND channel_id = {channel_id} AND user_id = {reader_id};
        """) == "1", "the DM is recorded so DELETE can take it back"
    # The delivery counts are visible through GET.
    counts = next(a for a in call("GET", "/admin/announcements", admin_token)["announcements"] if a["id"] == selected["id"])
    assert counts["delivery"] == {"queued": 0, "delivering": 0, "delivered": 1, "failed": 0}, counts
    # The recipient sees the DM in their own DM list, authored by the official account.
    # Discord's DM list is GET /users/@me/channels (ChatEndpoints.ListDms), not /dms.
    dms = call("GET", "/users/@me/channels", reader_token)
    conversation = next(d for d in dms if d["id"] == str(channel_id))
    assert conversation["recipients"][0]["username"] == "official" and conversation["recipients"][0]["system"] is True, conversation
    assert call("GET", f"/channels/{channel_id}/messages", reader_token)[0]["content"] == "Hello *selected* reader"

    # "everyone" reaches every real account except the official account and the system; "staff" reaches operators.
    everyone = call("POST", "/admin/announcements", admin_token, {"body": "To everyone", "audience": "everyone"}, expected=201)
    assert everyone["recipient_count"] == 4, everyone  # admin, reader, outsider, third (not the official account)
    staff = call("POST", "/admin/announcements", admin_token, {"body": "To staff", "audience": "staff"}, expected=201)
    assert staff["recipient_count"] == 1 and sql(datasource, f"SELECT user_id FROM dbo.announcement_deliveries WHERE announcement_id = {staff['id']};") == str(admin_id), staff
    assert wait_for(lambda: sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id IN ({everyone['id']}, {staff['id']}) AND status <> 'delivered';")) == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id = {everyone['id']} AND user_id = {official_id};") == "0"

    # DELETE takes the announcement, its spool rows and the delivered DM back.
    message_ids = sql(datasource, f"SELECT message_id FROM dbo.announcement_messages WHERE announcement_id = {selected['id']};")
    call("DELETE", f"/admin/announcements/{selected['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/announcements/{selected['id']}", admin_token, expected=404)
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.announcements WHERE id = {selected['id']};") == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id = {selected['id']};") == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_messages WHERE announcement_id = {selected['id']};") == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.messages WHERE id = {message_ids};") == "0", "the DM was deleted"
    assert call("GET", "/admin/announcements", admin_token)["announcements"][0]["id"] == staff["id"], "newest first"

    # PATCH /official: the official account's profile picture.
    call("PATCH", "/admin/announcements/official", admin_token, {"avatar": "not-a-data-uri"}, expected=400)
    avatar_set = call("PATCH", "/admin/announcements/official", admin_token, {"avatar": "data:image/png;base64," + base64.b64encode(png(4, 4)).decode()})
    assert re.fullmatch(r"[0-9a-f]{32}", avatar_set["avatar"]), avatar_set
    assert sql(datasource, f"SELECT avatar FROM dbo.users WHERE id = {official_id};") == avatar_set["avatar"]
    avatar_cleared = call("PATCH", "/admin/announcements/official", admin_token, {"avatar": None})
    # dbo.users.avatar is NOT NULL, so clearing stores the empty string registration uses for "no avatar".
    assert avatar_cleared["avatar"] is None and sql(datasource, f"SELECT COUNT(*) FROM dbo.users WHERE id = {official_id} AND avatar = N'';") == "1"

    # =====================================================================
    # A. Conversations with the official account
    # =====================================================================
    # The "everyone" announcement opened a DM with each recipient, so every user has a conversation.
    conversations = call("GET", "/admin/conversations?offset=0", admin_token)
    assert conversations["has_more"] is False and len(conversations["users"]) == 4, conversations
    assert all(u["has_replied"] is False for u in conversations["users"]), "nobody has replied yet"
    by_id = {u["id"]: u for u in conversations["users"]}
    assert by_id[str(reader_id)]["channel_id"] is not None and by_id[str(reader_id)]["username"] == reader_name, by_id
    assert call("GET", f"/admin/conversations?offset=0&q={reader_name[:10]}", admin_token)["users"][0]["id"] == str(reader_id)
    assert call("GET", f"/admin/conversations?offset=0&q={reader_id}", admin_token)["users"][0]["id"] == str(reader_id), "search by id"
    assert call("GET", "/admin/conversations?offset=0&q=zzzznope", admin_token)["users"] == []
    call("GET", "/admin/conversations?offset=notanumber", admin_token, expected=400)
    call("GET", "/admin/conversations?q=" + "x" * 101, admin_token, expected=400)

    # GET one conversation (empty until someone posts), then POST as the official account.
    third_conversation = call("GET", f"/admin/conversations/{third_id}", admin_token)
    assert third_conversation["channel_id"] is not None and third_conversation["messages"][-1]["content"] == "To everyone", third_conversation
    assert third_conversation["messages"][-1]["author_id"] == str(official_id), third_conversation
    assert third_conversation["official"]["id"] == str(official_id) and third_conversation["user"]["id"] == str(third_id), third_conversation
    assert third_conversation["max_characters"] == 4000 and third_conversation["has_more"] is False, third_conversation
    call("GET", f"/admin/conversations/{third_id}?before=notanumber", admin_token, expected=400)
    call("GET", "/admin/conversations/999999999999999999", admin_token, expected=404)
    call("POST", f"/admin/conversations/{third_id}", admin_token, {"content": "   "}, expected=400)
    call("POST", f"/admin/conversations/{third_id}", admin_token, {"content": "x" * 4001}, expected=400)
    call("POST", "/admin/conversations/999999999999999999", admin_token, {"content": "hi"}, expected=404)

    sent = call("POST", f"/admin/conversations/{third_id}", admin_token, {"content": "  A reply from staff  "}, expected=201)
    assert sent["channel_id"] == third_conversation["channel_id"], sent
    third_conversation = call("GET", f"/admin/conversations/{third_id}", admin_token)
    assert third_conversation["messages"][-1] == {**third_conversation["messages"][-1], "content": "A reply from staff", "author_id": str(official_id), "readable": True}, third_conversation["messages"][-1]
    # The audit log records the staff message (upstream AuditLogEvents.ADMIN_OFFICIAL_MESSAGE_SEND).
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.audit_logs WHERE user_id = {admin_id} AND target_id = {third_id} AND action_type = 2001;") == "1"
    # The recipient's own message makes has_replied true and sorts the user first.
    call("POST", f"/channels/{third_conversation['channel_id']}/messages", third_token, {"content": "A user reply"}, expected=200)
    conversations = call("GET", "/admin/conversations?offset=0", admin_token)
    assert conversations["users"][0]["id"] == str(third_id) and conversations["users"][0]["has_replied"] is True, conversations
    conversation = call("GET", f"/admin/conversations/{third_id}", admin_token)
    assert conversation["messages"][-1]["author_id"] == str(third_id) and conversation["messages"][-1]["content"] == "A user reply", conversation
    # Paging: `before` walks back through the conversation.
    older = call("GET", f"/admin/conversations/{third_id}?before={conversation['messages'][-1]['id']}", admin_token)
    assert len(older["messages"]) == 2 and all(int(m["id"]) < int(conversation["messages"][-1]["id"]) for m in older["messages"]), older

    # =====================================================================
    # Branding images: a bare filename is served from Spacebar:Branding:Directory
    # =====================================================================
    def set_config(key, value):
        encoded = json.dumps(value).replace("'", "''")
        sql(datasource, f"MERGE dbo.config AS t USING (SELECT N'{key}' AS k, N'{encoded}' AS v) AS s ON t.[key]=s.k "
                        f"WHEN MATCHED THEN UPDATE SET [value]=s.v WHEN NOT MATCHED THEN INSERT([key],[value]) VALUES(s.k,s.v);")

    set_config("general_image", "icon.png")
    set_config("client_logo", "wordmark.svg")
    icon_bytes, icon_headers = page("GET", "/static/email/icon.png")
    assert icon_bytes == BRAND_ICON and icon_headers.get("Content-Type") == "image/png", (icon_headers, icon_bytes[:20])
    assert icon_headers.get("Cache-Control") == "public, max-age=21600", dict(icon_headers)
    wordmark_bytes, wordmark_headers = page("GET", "/static/wordmark")
    assert wordmark_bytes == BRAND_WORDMARK and wordmark_headers.get("Content-Type", "").startswith("image/svg+xml"), wordmark_headers
    email_wordmark, _ = page("GET", "/static/email/wordmark.png")
    assert email_wordmark == BRAND_WORDMARK
    # A value that escapes the branding directory is refused: the icon route falls back to the
    # embedded logo instead of serving the outside file.
    set_config("general_image", "../outside.png")
    escaped, _ = page("GET", "/static/email/icon.png")
    assert escaped != OUTSIDE_BRAND and escaped.startswith(b"\x89PNG\r\n\x1a\n"), escaped[:20]
    set_config("general_image", "icon.png")
    # developers.ts activityHost: scheme and path are stripped from the configured host.
    developer_html = page("GET", "/developers")[0].decode()
    assert '"activityHost":"activities.example.com"' in developer_html, developer_html

    # Unauthenticated requests are refused with the common 400/40001, not a 500.
    status, body, _ = http(origin, "GET", "/api/v9/admin/announcements")
    assert status == 400 and body["code"] == 40001, (status, body)
    checks += 1

    print(f"PASS: {checks} admin-content HTTP checks (rights gate for {len(denied)} non-operator admin calls; "
          "blog categories/posts/changelogs CRUD + reorder, site image upload + Markdown preview; "
          "public blog listing/category/post/search/Atom feed; "
          "help categories/sections/articles CRUD + reorder + cascade deletes; "
          "public support home/category/article/search + vote counting and cookie de-duplication; "
          "announcements validate/queue/deliver to the selected recipient as an official DM, everyone/staff audiences, "
          "delete takes the DM back, official avatar; conversations list/search/read/send/paging + audit log)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-admincontent-") as directory:
        # mkdtemp grants only SYSTEM/Administrators; the LocalDB service needs the interactive user too.
        grant = os.environ.get("USERDOMAIN", "") + chr(92) + os.environ.get("USERNAME", "") + ":(OI)(CI)F"
        subprocess.run(["icacls", directory, "/grant", grant], check=False, capture_output=True)
        branding = Path(directory) / "branding"
        branding.mkdir()
        (branding / "icon.png").write_bytes(BRAND_ICON)
        (branding / "wordmark.svg").write_bytes(BRAND_WORDMARK)
        (Path(directory) / "outside.png").write_bytes(OUTSIDE_BRAND)
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "Spacebar__General__InstanceName": "Spacebar Check",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Spacebar__guild__autoJoin__enabled": "false",
                        # This contract is not the rate-limit test; keep its fixture writes unthrottled.
                        "Spacebar__Limits__Rate__Enabled": "false",
                        "Spacebar__Branding__Directory": str(branding),
                        "Spacebar__Client__ActivityApplicationHost": "https://activities.example.com/some/path"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
