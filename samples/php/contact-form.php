<?php

declare(strict_types=1);

/**
 * Contact form handler that sends the message through MailSenderService.
 *
 * Reads the POST fields name, email, subject (optional) and message.
 * Answers {"response":"success"} or {"response":"error","errorMessage":"..."}.
 * Needs PHP 8.2 or later with the curl and mbstring extensions.
 */

const MAX_NAME_LENGTH = 100;
const MAX_SUBJECT_LENGTH = 150;
const MAX_MESSAGE_LENGTH = 5000;
const MAX_ATTEMPTS = 2;

/** A problem that the visitor can correct. */
final class InvalidInputException extends RuntimeException
{
}

function readField(string $name, int $maxLength): string
{
    $value = $_POST[$name] ?? '';
    if (!is_string($value) || !mb_check_encoding($value, 'UTF-8')) {
        throw new InvalidInputException('The form contains invalid characters.');
    }

    $value = trim($value);
    if (mb_strlen($value) > $maxLength) {
        throw new InvalidInputException("The field '{$name}' may have at most {$maxLength} characters.");
    }

    return $value;
}

function readSetting(string $name, ?string $default = null): string
{
    $value = trim((string) getenv($name));
    if ($value !== '') {
        return $value;
    }

    // There is deliberately no default for the API key: a key in source code ends up in every copy of it.
    return $default ?? throw new RuntimeException("The environment variable {$name} is not set.");
}

/** @return array<string, mixed> */
function createPayload(): array
{
    $name = readField('name', MAX_NAME_LENGTH);
    $email = readField('email', 254);
    $subject = readField('subject', MAX_SUBJECT_LENGTH);
    $message = readField('message', MAX_MESSAGE_LENGTH);

    if (filter_var($email, FILTER_VALIDATE_EMAIL) === false) {
        throw new InvalidInputException('Please provide a valid email address.');
    }

    if ($message === '') {
        throw new InvalidInputException('Please provide a message.');
    }

    $escape = static fn (string $text): string => htmlspecialchars($text, ENT_QUOTES, 'UTF-8');

    return [
        'fromEmail' => readSetting('MAILSERVICE_FROM'),
        'toEmails' => [readSetting('CONTACT_RECIPIENT')],
        'subject' => 'Contact form: ' . ($subject !== '' ? $subject : 'Website enquiry'),
        'messageType' => 'Both',
        'plainTextBody' => "Name: {$name}\nEmail: {$email}\n\n{$message}",
        'htmlBody' => "<p><strong>Name:</strong> {$escape($name)}</p>"
            . "<p><strong>Email:</strong> {$escape($email)}</p>"
            . "<p><strong>Message:</strong><br>" . nl2br($escape($message)) . '</p>',
    ];
}

/**
 * Hands the message to the service and returns as soon as it is stored there.
 */
function submit(string $json): void
{
    $headers = [
        'Content-Type: application/json',
        'X-Api-Key: ' . readSetting('MAILSERVICE_API_KEY'),
        // The visitor does not wait for the mail server; the service delivers and retries in the background.
        'Prefer: respond-async',
        // The same message gives the same key, so a double click or a second try does not create a second email.
        'Idempotency-Key: contact-' . hash('sha256', $json),
    ];

    for ($attempt = 1; ; $attempt++) {
        $retryAfter = null;
        $curl = curl_init(rtrim(readSetting('MAILSERVICE_URL', 'https://mailservice.taskscape.com'), '/') . '/api/mail/send');
        curl_setopt_array($curl, [
            CURLOPT_POSTFIELDS => $json,
            CURLOPT_HTTPHEADER => $headers,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_CONNECTTIMEOUT => 5,
            CURLOPT_TIMEOUT => 10,
            // Certificates are checked, against the Windows certificate store when PHP has no list of its own.
            // Never turn the check off: the API key would go to anyone who answers.
            CURLOPT_SSL_OPTIONS => CURLSSLOPT_NATIVE_CA,
            CURLOPT_HEADERFUNCTION => static function ($curl, string $line) use (&$retryAfter): int {
                if (preg_match('/^retry-after:\s*(\d+)/i', $line, $match) === 1) {
                    $retryAfter = (int) $match[1];
                }

                return strlen($line);
            },
        ]);

        $body = curl_exec($curl);
        $status = curl_getinfo($curl, CURLINFO_RESPONSE_CODE);
        $answer = $body === false ? null : json_decode($body, true);

        // 202 is the normal answer. 200 is returned when the same message was sent before.
        if ($status === 200 || $status === 202) {
            return;
        }

        $problem = $body === false
            ? 'no answer: ' . curl_error($curl)
            : sprintf('HTTP %d %s (trace %s)', $status, $answer['code'] ?? '', $answer['traceId'] ?? '');

        // Only a missing answer or a short wait is worth repeating while the visitor waits.
        $canRepeat = $body === false || ($retryAfter !== null && $retryAfter <= 2);
        if ($attempt === MAX_ATTEMPTS || !$canRepeat) {
            throw new RuntimeException("MailSenderService did not accept the message: {$problem}");
        }

        sleep($retryAfter ?? 1);
    }
}

function respond(int $status, array $answer): void
{
    http_response_code($status);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode($answer, JSON_THROW_ON_ERROR | JSON_UNESCAPED_UNICODE);
}

try {
    if (($_SERVER['REQUEST_METHOD'] ?? '') !== 'POST') {
        throw new InvalidInputException('Please use the contact form.');
    }

    submit(json_encode(createPayload(), JSON_THROW_ON_ERROR));
    respond(200, ['response' => 'success']);
} catch (InvalidInputException $exception) {
    respond(200, ['response' => 'error', 'errorMessage' => $exception->getMessage()]);
} catch (Throwable $exception) {
    // The details are for the operator only. Neither the visitor's data nor the API key is logged.
    error_log('Contact form: ' . $exception->getMessage());
    respond(200, ['response' => 'error', 'errorMessage' => 'Your message could not be sent. Please try again later.']);
}
