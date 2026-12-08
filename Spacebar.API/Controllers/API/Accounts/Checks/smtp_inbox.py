"""Loopback-only SMTP receiver for Check-Accounts.ps1. No delivery outside the test process."""
import json
import socketserver
from email import policy
from email.parser import BytesParser


class Inbox(socketserver.StreamRequestHandler):
    def reply(self, text):
        self.wfile.write(text.encode("ascii") + b"\r\n")

    def handle(self):
        self.request.settimeout(20)
        self.reply("220 localhost account-check SMTP")
        while line := self.rfile.readline(8192):
            command = line.split(maxsplit=1)[0].upper()
            if command in (b"EHLO", b"HELO", b"MAIL", b"RCPT", b"RSET", b"NOOP"):
                self.reply("250 localhost")
            elif command == b"DATA":
                self.reply("354 end with CRLF.CRLF")
                lines = []
                while line := self.rfile.readline(65536):
                    if line == b".\r\n":
                        break
                    lines.append(line[1:] if line.startswith(b"..") else line)
                    if len(lines) > 1024:
                        return
                message = BytesParser(policy=policy.default).parsebytes(b"".join(lines))
                print(json.dumps({"to": str(message["To"]), "subject": str(message["Subject"]), "text": message.get_content()}), flush=True)
                self.reply("250 accepted")
            elif command == b"QUIT":
                self.reply("221 goodbye")
                return
            else:
                self.reply("502 unsupported")


with socketserver.TCPServer(("127.0.0.1", 0), Inbox) as server:
    print(server.server_address[1], flush=True)
    server.serve_forever()
