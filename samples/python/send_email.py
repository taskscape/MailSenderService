#!/usr/bin/env python3
"""Send a plain-text email through MailSenderService, or look up its status."""

import argparse
import json
import os
import sys
import time
import uuid
from email.utils import parseaddr
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

BASE_URL = os.environ.get("MAILSERVICE_URL", "https://mailservice.taskscape.com").rstrip("/")
FROM_EMAIL = os.environ.get("MAILSERVICE_FROM", "donotreply@taskbeat.com")
API_KEY_VARIABLE = "MAILSERVICE_API_KEY"

# Must be longer than the 25 seconds the service waits before it answers 202.
TIMEOUT_SECONDS = 60
MAX_ATTEMPTS = 3
MAX_RETRY_DELAY_SECONDS = 60


class MailServiceError(Exception):
    """A problem to show to the user."""


def parse_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry-run", action="store_true", help="print the request without sending it")
    parser.add_argument("--async", dest="respond_async", action="store_true", help="do not wait for the result")
    parser.add_argument("--status", metavar="ID", help="show the status of an earlier message")
    parser.add_argument("recipients", nargs="?", help="one or more addresses, separated by commas")
    parser.add_argument("subject", nargs="?")
    parser.add_argument("message", nargs="?")
    arguments = parser.parse_args()
    if arguments.status is None and arguments.message is None:
        parser.error("recipients, subject and message are required")
    return arguments


def create_payload(arguments: argparse.Namespace) -> dict:
    recipients = [recipient.strip() for recipient in arguments.recipients.split(",")]
    for recipient in recipients:
        if "@" not in recipient or parseaddr(recipient)[1] != recipient:
            raise MailServiceError(f"Recipient is not a valid email address: {recipient}")
    if not arguments.subject.strip() or not arguments.message.strip():
        raise MailServiceError("Subject and message must not be empty.")

    # Every recipient receives a separate email and does not see the others.
    return {
        "fromEmail": FROM_EMAIL,
        "toEmails": recipients,
        "subject": arguments.subject,
        "messageType": "PlainText",
        "plainTextBody": arguments.message,
    }


def read_api_key() -> str:
    api_key = os.environ.get(API_KEY_VARIABLE, "").strip()
    if not api_key:
        raise MailServiceError(f"Set the environment variable {API_KEY_VARIABLE} to your API key.")
    return api_key


def call(request: Request) -> tuple[int, str, str | None]:
    """Return the status code, the body and the Retry-After header of any answer."""
    try:
        with urlopen(request, timeout=TIMEOUT_SECONDS) as response:
            return response.status, response.read().decode("utf-8"), None
    except HTTPError as error:
        return error.code, error.read().decode("utf-8", errors="replace"), error.headers.get("Retry-After")


def send(payload: dict, api_key: str, respond_async: bool) -> tuple[int, str]:
    headers = {
        "Content-Type": "application/json",
        "X-Api-Key": api_key,
        # Created once and repeated with every attempt: the service never sends the message twice.
        # In an application, derive it from your own data, for example "order-4711-confirmation".
        "Idempotency-Key": str(uuid.uuid4()),
    }
    if respond_async:
        headers["Prefer"] = "respond-async"
    request = Request(
        f"{BASE_URL}/api/mail/send",
        data=json.dumps(payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )

    for attempt in range(1, MAX_ATTEMPTS + 1):
        delay = 2.0**attempt
        try:
            status, body, retry_after = call(request)
            # The service adds Retry-After exactly when it did not accept the message and a repeat makes sense.
            if retry_after is None:
                return status, body
            problem = f"HTTP {status}"
            if retry_after.isdigit():
                delay = float(retry_after)
        except (URLError, TimeoutError, ConnectionError) as error:
            # No answer: the message may have been accepted, which is why the Idempotency-Key matters.
            problem = str(getattr(error, "reason", error))

        if attempt == MAX_ATTEMPTS:
            raise MailServiceError(f"The service could not be used after {MAX_ATTEMPTS} attempts: {problem}")
        delay = min(delay, MAX_RETRY_DELAY_SECONDS)
        print(f"Attempt {attempt} failed ({problem}). Trying again in {delay:.0f} s.", file=sys.stderr)
        time.sleep(delay)

    raise AssertionError("unreachable")


def show_result(status: int, body: str) -> int:
    try:
        answer = json.loads(body)
    except ValueError as error:
        raise MailServiceError(f"The service returned HTTP {status} with an unexpected body.") from error

    # 200: sent to everyone. 202: stored, delivery continues. 207: sent to some recipients only.
    if status in (200, 202, 207):
        print(f"{answer['message']} Message id: {answer['id']}")
    else:
        # "code" is stable and meant for programs; "traceId" helps support to find the request.
        print(
            f"HTTP {status} {answer.get('code')}: {answer.get('detail')} (trace {answer.get('traceId')})",
            file=sys.stderr,
        )

    for recipient in answer.get("recipients", []):
        reason = " - ".join(filter(None, (recipient["code"], recipient["detail"])))
        print(f"  {recipient['email']}: {recipient['status']}{f' ({reason})' if reason else ''}")

    if status == 202:
        print(f"Do not send it again. Check it with: --status {answer['id']}")
    return 0 if status in (200, 202) and answer["status"] in ("Sent", "Pending") else 1


def main() -> int:
    try:
        arguments = parse_arguments()
        if arguments.status is not None:
            headers = {"X-Api-Key": read_api_key()}
            status, body, _ = call(Request(f"{BASE_URL}/api/mail/messages/{arguments.status}", headers=headers))
            return show_result(status, body)

        payload = create_payload(arguments)
        if arguments.dry_run:
            print(f"Prepared request for {BASE_URL}/api/mail/send:")
            print(json.dumps(payload, ensure_ascii=False))
            return 0

        return show_result(*send(payload, read_api_key(), arguments.respond_async))
    except (MailServiceError, URLError, TimeoutError, ConnectionError) as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
