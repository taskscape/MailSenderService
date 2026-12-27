using MailService.Api.Configuration;
using MailService.Api.Infrastructure;
using MailService.Api.Outbox;
using MailService.Api.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MailService.Api.Tests;

public sealed class OutboxStoreTests : IDisposable
{
    private readonly string directory = MailServiceApp.CreateTemporaryDirectory();
    private readonly ManualTimeProvider time = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Crash_before_transmission_repeats_the_delivery()
    {
        var store = CreateStore();
        var id = store.Enqueue(Message()).MessageId;
        var first = store.ClaimNext()!;

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(store.RecoverExpiredLeases());
        Assert.Null(store.ClaimNext());

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(store.RecoverExpiredLeases());
        var second = store.ClaimNext()!;
        Assert.Equal(first.DeliveryId, second.DeliveryId);
        Assert.False(store.GetMessage(id)!.IsFinal);
    }

    [Fact]
    public void Crash_during_transmission_is_unknown_and_never_repeated()
    {
        var store = CreateStore();
        var id = store.Enqueue(Message()).MessageId;
        store.MarkTransmitting(store.ClaimNext()!.DeliveryId);

        time.Advance(TimeSpan.FromMinutes(3));

        Assert.Single(store.RecoverExpiredLeases());
        Assert.Null(store.ClaimNext());
        Assert.Equal(DeliveryStatus.Unknown, store.GetMessage(id)!.Deliveries[0].Status);
    }

    [Fact]
    public void Message_content_is_removed_after_the_last_result()
    {
        var store = CreateStore();
        store.Enqueue(Message("a@x.test", "b@x.test"));

        store.Complete(store.ClaimNext()!.DeliveryId, DeliveryStatus.Sent, null, null, null);
        Assert.Equal(1L, CountMessagesWithContent());
        store.Complete(store.ClaimNext()!.DeliveryId, DeliveryStatus.Failed, "rejected", null, null);
        Assert.Equal(0L, CountMessagesWithContent());
    }

    [Fact]
    public void Old_results_are_deleted_but_pending_messages_are_kept()
    {
        var store = CreateStore();
        var finished = store.Enqueue(Message()).MessageId;
        store.Complete(store.ClaimNext()!.DeliveryId, DeliveryStatus.Sent, null, null, null);
        var pending = store.Enqueue(Message()).MessageId;

        time.Advance(TimeSpan.FromHours(73));

        Assert.Equal(1, store.DeleteOldMessages());
        Assert.Null(store.GetMessage(finished));
        Assert.NotNull(store.GetMessage(pending));
    }

    [Fact]
    public void Full_queue_refuses_messages()
    {
        var store = CreateStore(new MailServiceOptions { MaxPendingDeliveries = 2 });

        Assert.Equal(EnqueueOutcome.Created, store.Enqueue(Message("a@x.test", "b@x.test")).Outcome);
        Assert.Equal(EnqueueOutcome.QueueFull, store.Enqueue(Message()).Outcome);
    }

    [Theory]
    [InlineData(1, 0.8, 1.2)]
    [InlineData(5, 12.8, 19.2)]
    [InlineData(500, 720, 1080)]
    public void Retry_delay_grows_up_to_a_limit(int attempt, double minimum, double maximum) =>
        Assert.InRange(OutboxWorker.GetRetryDelay(attempt).TotalSeconds, minimum, maximum);

    private OutboxStore CreateStore(MailServiceOptions? options = null)
    {
        var store = new OutboxStore(DataDirectory.Resolve(directory, directory), Options.Create(options ?? new MailServiceOptions()), time);
        store.Initialize();
        return store;
    }

    private static NewMessage Message(params string[] recipients) =>
        new(null, false, "from@x.test", recipients.Length == 0 ? ["to@x.test"] : recipients, "Subject", "Text", null);

    private object? CountMessagesWithContent()
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "outbox.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE subject IS NOT NULL OR text_body IS NOT NULL";
        return command.ExecuteScalar();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }
}
