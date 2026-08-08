<?php

declare(strict_types=1);

const MAIL_SERVICE_ENDPOINT = 'https://mailservice.taskscape.com/api/mail/send';
const FROM_EMAIL = 'donotreply@taskbeat.com';
const API_KEY = '';

/**
 * Sends a plain-text email through MailSenderService.
 *
 * Usage:
 *   C:\Tools\PHP\php.exe send-email.php recipient@example.com "Subject" "Message"
 *   C:\Tools\PHP\php.exe send-email.php --dry-run recipient@example.com "Subject" "Message"
 */

function fail(string $message): never
{
    fwrite(STDERR, $message . PHP_EOL);
    exit(1);
}

$arguments = array_slice($argv, 1);
$dryRun = false;

if (($arguments[0] ?? null) === '--dry-run') {
    $dryRun = true;
    array_shift($arguments);
}

if (count($arguments) !== 3) {
    fail('Usage: php send-email.php [--dry-run] <recipient> <subject> <message>');
}

[$recipient, $subject, $message] = $arguments;

if (filter_var($recipient, FILTER_VALIDATE_EMAIL) === false) {
    fail("Recipient is not a valid email address: {$recipient}");
}

if (trim($subject) === '' || trim($message) === '') {
    fail('Subject and message must not be empty.');
}

try {
    $payload = json_encode([
        'apiKey' => API_KEY,
        'fromEmail' => FROM_EMAIL,
        'toEmails' => [$recipient],
        'subject' => $subject,
        'messageType' => 'PlainText',
        'plainTextBody' => $message,
    ], JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE);
} catch (JsonException $exception) {
    fail("Could not encode the mail request: {$exception->getMessage()}");
}

if ($dryRun) {
    echo "Prepared request for " . MAIL_SERVICE_ENDPOINT . ':' . PHP_EOL;
    echo json_encode([
        'apiKey' => '[redacted]',
        'fromEmail' => FROM_EMAIL,
        'toEmails' => [$recipient],
        'subject' => $subject,
        'messageType' => 'PlainText',
        'plainTextBody' => $message,
    ], JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE) . PHP_EOL;
    exit(0);
}

$payloadFile = tempnam(sys_get_temp_dir(), 'mailservice-');
if ($payloadFile === false) {
    fail('Could not create a temporary request file.');
}

try {
    if (file_put_contents($payloadFile, $payload) === false) {
        fail('Could not write the request payload.');
    }

    // The supplied PHP runtime has no curl or OpenSSL extension. Windows curl.exe
    // provides HTTPS through Schannel without exposing the API key on the command line.
    $command = [
        'curl.exe',
        '--silent',
        '--show-error',
        '--request', 'POST',
        MAIL_SERVICE_ENDPOINT,
        '--header', 'Content-Type: application/json',
        '--data-binary', '@' . $payloadFile,
        '--write-out', "\n%{http_code}",
    ];
    $process = proc_open($command, [
        0 => ['pipe', 'r'],
        1 => ['pipe', 'w'],
        2 => ['pipe', 'w'],
    ], $pipes);

    if (!is_resource($process)) {
        fail('Could not start curl.exe.');
    }

    fclose($pipes[0]);
    $output = stream_get_contents($pipes[1]);
    fclose($pipes[1]);
    $errorOutput = stream_get_contents($pipes[2]);
    fclose($pipes[2]);
    $exitCode = proc_close($process);

    if ($exitCode !== 0) {
        fail("The request could not be sent: " . trim($errorOutput));
    }

    $statusSeparator = strrpos($output, "\n");
    if ($statusSeparator === false) {
        fail('The service response did not include an HTTP status code.');
    }

    $responseBody = substr($output, 0, $statusSeparator);
    $statusCode = (int) substr($output, $statusSeparator + 1);
    if ($statusCode < 200 || $statusCode >= 300) {
        fail("MailSenderService returned HTTP {$statusCode}: {$responseBody}");
    }

    echo "Email accepted by MailSenderService (HTTP {$statusCode})." . PHP_EOL;
    echo $responseBody . PHP_EOL;
} finally {
    if (is_file($payloadFile)) {
        unlink($payloadFile);
    }
}
