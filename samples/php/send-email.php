<?php

declare(strict_types=1);

/**
 * Sends a plain-text email through MailSenderService, or looks up its status.
 *
 * Usage:
 *   php send-email.php [--dry-run] [--async] <recipient[,recipient...]> <subject> <message>
 *   php send-email.php --status <message id>
 */

const API_KEY_VARIABLE = 'MAILSERVICE_API_KEY';

// Must be longer than the 25 seconds the service waits before it answers 202.
const TIMEOUT_SECONDS = 60;
const MAX_ATTEMPTS = 3;
const MAX_RETRY_DELAY_SECONDS = 60;

const USAGE = <<<'TEXT'
Usage:
  php send-email.php [--dry-run] [--async] <recipient[,recipient...]> <subject> <message>
  php send-email.php --status <message id>
TEXT;

/** The service gave no answer, so it is unknown whether it accepted the request. */
final class NoAnswerException extends RuntimeException
{
}

function baseUrl(): string
{
    return rtrim(getenv('MAILSERVICE_URL') ?: 'https://mailservice.taskscape.com', '/');
}

function readApiKey(): string
{
    $apiKey = trim((string) getenv(API_KEY_VARIABLE));
    if ($apiKey === '') {
        throw new RuntimeException('Set the environment variable ' . API_KEY_VARIABLE . ' to your API key.');
    }

    return $apiKey;
}

function writeTemporaryFile(string $content): string
{
    $path = tempnam(sys_get_temp_dir(), 'mailservice-');
    if ($path === false || file_put_contents($path, $content) === false) {
        throw new RuntimeException('Could not write a temporary request file.');
    }

    return $path;
}

/**
 * Calls the service with the Windows-provided curl.exe, because the supplied PHP runtime has no
 * curl or OpenSSL extension.
 *
 * @param list<string> $headers
 * @return array{status: int, body: string, retryAfter: string}
 */
function call(string $path, array $headers, ?string $payload = null): array
{
    $files = [];
    try {
        // Files are used because command-line arguments are visible to other users of the computer.
        $files[] = $headerFile = writeTemporaryFile(implode("\n", $headers) . "\n");
        $command = [
            'curl.exe',
            '--silent',
            '--show-error',
            '--max-time', (string) TIMEOUT_SECONDS,
            '--header', '@' . $headerFile,
            '--write-out', "\n%{http_code} %header{retry-after}",
        ];
        if ($payload !== null) {
            $files[] = $payloadFile = writeTemporaryFile($payload);
            array_push($command, '--data-binary', '@' . $payloadFile);
        }

        $command[] = baseUrl() . $path;
        $process = proc_open($command, [0 => ['pipe', 'r'], 1 => ['pipe', 'w'], 2 => ['pipe', 'w']], $pipes);
        if (!is_resource($process)) {
            throw new RuntimeException('Could not start curl.exe.');
        }

        fclose($pipes[0]);
        $output = stream_get_contents($pipes[1]);
        fclose($pipes[1]);
        $errorOutput = stream_get_contents($pipes[2]);
        fclose($pipes[2]);
        if (proc_close($process) !== 0) {
            throw new NoAnswerException(trim($errorOutput));
        }

        $separator = strrpos($output, "\n");
        [$status, $retryAfter] = explode(' ', substr($output, $separator + 1), 2);
        return ['status' => (int) $status, 'body' => substr($output, 0, $separator), 'retryAfter' => trim($retryAfter)];
    } finally {
        // Runs for exceptions too, but not for exit(), which is why errors are thrown and not exited on.
        array_map(unlink(...), $files);
    }
}

/**
 * @param array<string, mixed> $payload
 * @return array{status: int, body: string, retryAfter: string}
 */
function send(array $payload, bool $respondAsync): array
{
    $headers = [
        'Content-Type: application/json',
        'X-Api-Key: ' . readApiKey(),
        // Created once and repeated with every attempt: the service never sends the message twice.
        // In an application, derive it from your own data, for example "order-4711-confirmation".
        'Idempotency-Key: ' . bin2hex(random_bytes(16)),
    ];
    if ($respondAsync) {
        $headers[] = 'Prefer: respond-async';
    }

    $json = encode($payload);
    for ($attempt = 1; ; $attempt++) {
        $delay = 2 ** $attempt;
        try {
            $answer = call('/api/mail/send', $headers, $json);
            // The service adds Retry-After exactly when it did not accept the message and a repeat makes sense.
            if ($answer['retryAfter'] === '') {
                return $answer;
            }

            $problem = 'HTTP ' . $answer['status'];
            $delay = ctype_digit($answer['retryAfter']) ? (int) $answer['retryAfter'] : $delay;
        } catch (NoAnswerException $exception) {
            // The message may have been accepted, which is why the Idempotency-Key matters.
            $problem = $exception->getMessage();
        }

        if ($attempt === MAX_ATTEMPTS) {
            throw new RuntimeException('The service could not be used after ' . MAX_ATTEMPTS . " attempts: {$problem}");
        }

        $delay = min($delay, MAX_RETRY_DELAY_SECONDS);
        fwrite(STDERR, "Attempt {$attempt} failed ({$problem}). Trying again in {$delay} s." . PHP_EOL);
        sleep($delay);
    }
}

/**
 * @param array{status: int, body: string, retryAfter: string} $response
 * @return int Process exit code.
 */
function showResult(array $response): int
{
    $status = $response['status'];
    $answer = json_decode($response['body'], true);
    if (!is_array($answer)) {
        throw new RuntimeException("The service returned HTTP {$status} with an unexpected body.");
    }

    // 200: sent to everyone. 202: stored, delivery continues. 207: sent to some recipients only.
    if (in_array($status, [200, 202, 207], true)) {
        echo "{$answer['message']} Message id: {$answer['id']}" . PHP_EOL;
    } else {
        // "code" is stable and meant for programs; "traceId" helps support to find the request.
        fwrite(STDERR, sprintf(
            'HTTP %d %s: %s (trace %s)' . PHP_EOL,
            $status,
            $answer['code'] ?? '',
            $answer['detail'] ?? '',
            $answer['traceId'] ?? ''
        ));
    }

    foreach ($answer['recipients'] ?? [] as $recipient) {
        $reason = implode(' - ', array_filter([$recipient['code'], $recipient['detail']]));
        echo "  {$recipient['email']}: {$recipient['status']}" . ($reason !== '' ? " ({$reason})" : '') . PHP_EOL;
    }

    if ($status === 202) {
        echo "Do not send it again. Check it with: --status {$answer['id']}" . PHP_EOL;
    }

    return in_array($status, [200, 202], true) && in_array($answer['status'], ['Sent', 'Pending'], true) ? 0 : 1;
}

/** @param array<string, mixed> $payload */
function encode(array $payload): string
{
    return json_encode($payload, JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE);
}

/** @param list<string> $arguments */
function main(array $arguments): int
{
    if (count($arguments) === 2 && $arguments[0] === '--status') {
        return showResult(call('/api/mail/messages/' . rawurlencode($arguments[1]), ['X-Api-Key: ' . readApiKey()]));
    }

    $dryRun = in_array('--dry-run', $arguments, true);
    $respondAsync = in_array('--async', $arguments, true);
    $arguments = array_values(array_diff($arguments, ['--dry-run', '--async']));
    if (count($arguments) !== 3) {
        throw new RuntimeException(USAGE);
    }

    [$recipientList, $subject, $message] = $arguments;
    $recipients = array_map(trim(...), explode(',', $recipientList));
    foreach ($recipients as $recipient) {
        if (filter_var($recipient, FILTER_VALIDATE_EMAIL) === false) {
            throw new RuntimeException("Recipient is not a valid email address: {$recipient}");
        }
    }

    if (trim($subject) === '' || trim($message) === '') {
        throw new RuntimeException('Subject and message must not be empty.');
    }

    // Every recipient receives a separate email and does not see the others.
    $payload = [
        'fromEmail' => getenv('MAILSERVICE_FROM') ?: 'donotreply@taskbeat.com',
        'toEmails' => $recipients,
        'subject' => $subject,
        'messageType' => 'PlainText',
        'plainTextBody' => $message,
    ];

    if ($dryRun) {
        echo 'Prepared request for ' . baseUrl() . '/api/mail/send:' . PHP_EOL . encode($payload) . PHP_EOL;
        return 0;
    }

    return showResult(send($payload, $respondAsync));
}

try {
    exit(main(array_slice($argv, 1)));
} catch (RuntimeException | JsonException $exception) {
    fwrite(STDERR, $exception->getMessage() . PHP_EOL);
    exit(1);
}
