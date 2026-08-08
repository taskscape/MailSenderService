#!/usr/bin/env python3
"""Send a plain-text email through MailSenderService."""

import argparse
import json
import sys
from email.utils import parseaddr
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

ENDPOINT = "https://mailservice.taskscape.com/api/mail/send"
FROM_EMAIL = "donotreply@taskbeat.com"
API_KEY = ""


def parse_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Send a plain-text email through MailSenderService."
    )
    parser.add_argument(
        "--dry-run", action="store_true", help="Print the request without sending it."
    )
    parser.add_argument("recipient", help="Email address that receives the message.")
    parser.add_argument("subject", help="Email subject.")
    parser.add_argument("message", help="Plain-text message body.")
    return parser.parse_args()


def main() -> int:
    arguments = parse_arguments()
    _, parsed_recipient = parseaddr(arguments.recipient)
    if parsed_recipient != arguments.recipient or "@" not in parsed_recipient:
        print(
            f"Recipient is not a valid email address: {arguments.recipient}",
            file=sys.stderr,
        )
        return 1

    if not arguments.subject.strip() or not arguments.message.strip():
        print("Subject and message must not be empty.", file=sys.stderr)
        return 1

    payload = {
        "apiKey": API_KEY,
        "fromEmail": FROM_EMAIL,
        "toEmails": [arguments.recipient],
        "subject": arguments.subject,
        "messageType": "PlainText",
        "plainTextBody": arguments.message,
    }

    if arguments.dry_run:
        print(f"Prepared request for {ENDPOINT}:")
        print(json.dumps({**payload, "apiKey": "[redacted]"}, ensure_ascii=False))
        return 0

    request = Request(
        ENDPOINT,
        data=json.dumps(payload).encode("utf-8"),
        headers={"Content-Type": "application/json", "Accept": "application/json"},
        method="POST",
    )
    try:
        with urlopen(request, timeout=30) as response:
            response_body = response.read().decode("utf-8", errors="replace")
            print(f"Email accepted by MailSenderService (HTTP {response.status}).")
            print(response_body)
            return 0
    except HTTPError as error:
        response_body = error.read().decode("utf-8", errors="replace")
        print(
            f"MailSenderService returned HTTP {error.code}: {response_body}",
            file=sys.stderr,
        )
        return 1
    except URLError as error:
        print(f"The request could not be sent: {error.reason}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
