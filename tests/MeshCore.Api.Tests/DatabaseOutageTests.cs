using System.Collections.Concurrent;
using MeshCore.Api.Hosting;
using MeshCore.Api.Radio;
using MeshCore.Client;
using MeshCore.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Api.Tests;

/// <summary>
/// A database that goes away while the API runs (the owner's remote MySQL, 2026-12-17): the API keeps running, answers
/// 503, takes nothing off the radio but keeps the delivery ticks it sends, and tries again every minute for 15 minutes,
/// then every 5 minutes, until it's back. Here the
/// "outage" is a SQLite file whose folder is moved away and back (no pooling, so nothing keeps the file open).
/// </summary>
public sealed class DatabaseOutageTests : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly DatabaseRetrySchedule Quick = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(200));

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"meshcore-outage-{Guid.NewGuid():N}", "data");
    private readonly ServiceProvider _services;

    public DatabaseOutageTests()
    {
        Directory.CreateDirectory(_folder);
        Settings = DatabaseSettings.Read(null, $"Data Source={Path.Combine(_folder, "meshcore.db")};Pooling=False", null, null, _folder, MeshDatabases.All);
        _services = new ServiceCollection().AddMeshDatabase(Settings).BuildServiceProvider();
        Store = _services.GetRequiredService<MeshStore>();
        State = _services.GetRequiredService<DatabaseState>();
    }

    private DatabaseSettings Settings { get; }

    private MeshStore Store { get; }

    private DatabaseState State { get; }

    private string Away => _folder + "-away";

    /// <summary>Beside the database's folder, so it stays when that's moved away.</summary>
    private UnsavedMessages Unsaved => new(Path.GetDirectoryName(_folder)!);

    /// <summary>A radio with the given messages queued; <paramref name="queue"/> shows what's still on it.</summary>
    private static Client.Tests.FakeRadio QueuedRadio(ConcurrentQueue<byte[]> queue) => new Client.Tests.FakeRadio().WithHandshake("Base")
        .On(0x04, [0x02, 0, 0, 0, 0], [0x04, 0, 0, 0, 0])
        .On(0x1F, Error(2))
        .On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);

    private static async Task<MeshCoreClient> ConnectedAsync(Client.Tests.FakeRadio fake)
    {
        var client = new MeshCoreClient(fake, new MeshCoreClientOptions { CommandTimeout = TimeSpan.FromSeconds(2) });
        await client.ConnectAsync();
        return client;
    }

    private async Task<DatabaseState> ReadyAsync()
    {
        await Store.MigrateAsync();
        State.SetReady("test");
        return State;
    }

    private void GoAway() => Directory.Move(_folder, Away);

    private void ComeBack() => Directory.Move(Away, _folder);

    /// <summary>A direct message sent before the outage, waiting for the tick with this ACK code.</summary>
    private async Task<long> SentAsync(uint ack)
    {
        var row = await Store.SaveOutgoingAsync(MessageKind.Direct, "0a0b0c0d0e0f", null, "me", "are you there?", "user-1");
        await Store.MarkSentAsync(row.Id, new MeshCore.Protocol.Frames.MessageSent(false, ack, TimeSpan.FromSeconds(30)));
        return row.Id;
    }

    /// <summary>The radio's delivery tick: the ACK code and the round trip, 2.4 s.</summary>
    private static byte[] Tick(uint ack) =>
        [0x82, (byte)ack, (byte)(ack >> 8), (byte)(ack >> 16), (byte)(ack >> 24), 0x60, 0x09, 0, 0];

    private MessageEntity Message(long id) => Store.GetMessageAsync(id).GetAwaiter().GetResult()!;

    private IReadOnlyList<MessageEntity> Incoming() =>
        [.. Store.GetMessagesAsync().GetAwaiter().GetResult().Where(m => m.Direction == MessageDirection.Incoming)];

    private DatabaseWatch Watch(ILogger<DatabaseWatch> log, DatabaseRetrySchedule? schedule = null) =>
        new(Store, State, Settings, TimeProvider.System, log, schedule ?? Quick);

    [Fact]
    public void The_schedule_is_every_minute_for_15_minutes_then_every_5_minutes()
    {
        var schedule = DatabaseRetrySchedule.Default;

        Assert.Equal(TimeSpan.FromMinutes(1), schedule.Next(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMinutes(1), schedule.Next(TimeSpan.FromMinutes(14.9)));
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.Next(TimeSpan.FromMinutes(15)));
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.Next(TimeSpan.FromHours(6)));
        Assert.Equal("every minute for 15 minutes, then every 5 minutes", schedule.Describe());
    }

    [Fact]
    public async Task A_lost_database_counts_as_unavailable_until_it_is_ready_again()
    {
        var state = new DatabaseState();
        Assert.False(state.SetLost("not ready yet anyway"));
        state.SetReady("8.0");
        var lost = state.WhenLostAsync(CancellationToken.None);
        Assert.False(lost.IsCompleted);

        Assert.True(state.SetLost("gone"));

        Assert.Equal(DatabaseStatus.Unavailable, state.Status);
        Assert.Equal("gone", state.LastError);
        await lost.WaitAsync(Wait);
        var ready = state.WhenReadyAsync(CancellationToken.None);
        Assert.False(ready.IsCompleted);
        state.SetReady();
        await ready.WaitAsync(Wait);
        Assert.Equal("8.0", state.Version); // kept when not read again
        Assert.False(state.WhenLostAsync(CancellationToken.None).IsCompleted); // armed for the next time
    }

    [Fact]
    public async Task A_database_lost_while_running_is_retried_until_it_is_back()
    {
        await ReadyAsync();
        var log = new ListLogger<DatabaseWatch>();
        var watch = Watch(log);
        await watch.StartAsync(CancellationToken.None);
        try
        {
            GoAway();
            await Assert.ThrowsAnyAsync<Exception>(() => Store.GetMessagesAsync()); // the first thing that needs it notices

            await WaitForAsync(() => !State.IsReady);
            Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.StartsWith("Lost the database, SQLite (", StringComparison.Ordinal)
                && l.Text.Contains("keeps running", StringComparison.Ordinal) && l.Text.Contains("tries again every", StringComparison.Ordinal));
            await WaitForAsync(() => log.Lines.Any(l => l.Level == LogLevel.Warning && l.Text.StartsWith("Still can't reach the database", StringComparison.Ordinal)));
            Assert.Equal(DatabaseStatus.Unavailable, State.Status);
            Assert.NotNull(State.LastError);

            ComeBack();
            await State.WhenReadyAsync(CancellationToken.None).WaitAsync(Wait);
            Assert.Contains(log.Lines, l => l.Level == LogLevel.Information && l.Text.StartsWith("The database is back", StringComparison.Ordinal));
            Assert.Null(State.LastError);
            Assert.Empty(await Store.GetMessagesAsync());

            // And again: the watch keeps going after the first outage.
            GoAway();
            await Assert.ThrowsAnyAsync<Exception>(() => Store.GetMessagesAsync());
            await WaitForAsync(() => !State.IsReady);
            ComeBack();
            await State.WhenReadyAsync(CancellationToken.None).WaitAsync(Wait);
            Assert.Equal(2, log.Lines.Count(l => l.Text.StartsWith("The database is back", StringComparison.Ordinal)));
        }
        finally
        {
            await watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_failed_query_on_a_database_that_still_answers_isnt_an_outage()
    {
        await ReadyAsync();
        var log = new ListLogger<DatabaseWatch>();
        var watch = Watch(log);

        State.ReportFailure(new InvalidOperationException("a constraint, say"));
        await watch.CheckAsync(CancellationToken.None);

        Assert.True(State.IsReady);
        Assert.DoesNotContain(log.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_battery_log_survives_a_lost_database_and_carries_on()
    {
        await ReadyAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var radio = new MeshRadio(Store, NullLogger<MeshRadio>.Instance);
        var log = new ListLogger<BatteryLogService>();
        using var service = new BatteryLogService(radio, Store, Options.Create(new BatteryLogOptions()), time, log, State);

        await service.StartAsync(CancellationToken.None);
        GoAway(); // before its first round: that's where the owner's API stopped
        // ExecuteAsync starts on its own thread: move the clock on until it has waited its 15 seconds.
        await WaitForAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(5));
            return log.Lines.Any(l => l.Text.StartsWith("Battery check failed", StringComparison.Ordinal));
        });
        State.SetLost("gone"); // as the watch would
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(100);
        Assert.False(service.ExecuteTask!.IsCompleted); // still running, waiting for the database

        ComeBack();
        State.SetReady();
        await WaitForAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return service.LastRun is not null;
        });
        await service.StopAsync(CancellationToken.None);

        Assert.False(service.ExecuteTask.IsFaulted);
        var self = (await Store.GetLatestBatteryReadingsAsync())[BatteryReadingEntity.Self];
        Assert.Equal("not connected", self.Latest.Note);
    }

    [Fact]
    public async Task The_radio_stays_connected_while_the_database_is_lost_and_nothing_it_sent_is_lost()
    {
        await ReadyAsync();
        var sent = await SentAsync(0xCAFE);
        var queue = new ConcurrentQueue<byte[]>();
        var radios = new ConcurrentQueue<Client.Tests.FakeRadio>();
        Client.Tests.FakeRadio NewRadio()
        {
            var fake = QueuedRadio(queue);
            radios.Enqueue(fake);
            return fake;
        }
        var radio = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
        var options = Options.Create(new RadioOptions
        {
            Connection = "192.168.1.212:5000",
            ReconnectDelays = [TimeSpan.FromMilliseconds(50)],
            PollInterval = TimeSpan.FromMinutes(5), // no poll: a poll could notice the outage before the first message is taken
        });
        var service = new RadioConnectionService(radio, options, NullLoggerFactory.Instance, TimeProvider.System,
            NullLogger<RadioConnectionService>.Instance, database: State)
        {
            TransportFactory = _ => NewRadio(),
        };
        var watch = Watch(new ListLogger<DatabaseWatch>());
        await watch.StartAsync(CancellationToken.None);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForAsync(() => radio.Status.State == RadioState.Connected);
            var fake = radios.Single();

            // The database goes; a message arrives. Popped off the radio before that's noticed, it can't be stored.
            GoAway();
            queue.Enqueue(ChannelMessage(0, "Bob: sent during the outage"));
            fake.Push([0x83]);
            await WaitForAsync(() => !State.IsReady);

            // Meanwhile: another message (left on the radio) and the tick for the message sent before.
            queue.Enqueue(ChannelMessage(0, "Bob: left on the radio"));
            fake.Push([0x83]);
            fake.Push(Tick(0xCAFE));
            await WaitForAsync(() => radio.KeptCount == 2); // the first message and the tick
            await Task.Delay(300);
            Assert.Single(queue); // nothing more taken off the radio
            Assert.Equal(RadioState.Connected, radio.Status.State); // and it stayed connected

            ComeBack();
            await WaitForAsync(() => Incoming().Count == 2 && Message(sent).Status == DeliveryStatus.Delivered);
            Assert.Equal(["left on the radio", "sent during the outage"], Incoming().Select(m => m.Text).Order());
            Assert.Equal(2400, Message(sent).RoundTripMs);
            Assert.Empty(queue);
            Assert.Equal(0, radio.KeptCount);
            Assert.Single(radios); // never reconnected
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_delivery_tick_the_database_refused_is_kept_on_disk_through_a_restart()
    {
        await ReadyAsync();
        var sent = await SentAsync(0xBEEF);
        var queue = new ConcurrentQueue<byte[]>();
        var fake = QueuedRadio(queue);
        await using (var client = await ConnectedAsync(fake))
        {
            var radio = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
            await radio.AttachAsync(client, "fake", DateTimeOffset.UtcNow, CancellationToken.None);

            // Gone, but not noticed yet: the tick arrives, and the database refuses it.
            GoAway();
            fake.Push(Tick(0xBEEF));
            await WaitForAsync(() => radio.KeptCount == 1);
            Assert.Single(Directory.GetFiles(Unsaved.Folder, "*.frame"));
        }

        // The API restarts; the database is back.
        ComeBack();
        Assert.Equal(DeliveryStatus.Sent, Message(sent).Status);
        await using var again = await ConnectedAsync(QueuedRadio(queue));
        var restarted = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
        await restarted.AttachAsync(again, "fake", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(DeliveryStatus.Delivered, Message(sent).Status);
        Assert.Equal(2400, Message(sent).RoundTripMs);
        Assert.Empty(Directory.GetFiles(Unsaved.Folder, "*.frame"));
        Assert.Empty(Incoming());
    }

    [Fact]
    public async Task Nothing_is_taken_off_the_radio_while_the_database_is_lost()
    {
        await ReadyAsync();
        var queue = new ConcurrentQueue<byte[]>();
        var fake = QueuedRadio(queue);
        await using var client = await ConnectedAsync(fake);
        var radio = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
        await radio.AttachAsync(client, "fake", DateTimeOffset.UtcNow, CancellationToken.None);

        State.SetLost("gone");
        queue.Enqueue(ChannelMessage(0, "Bob: one"));
        queue.Enqueue(ChannelMessage(0, "Bob: two"));
        Assert.Equal(0, await radio.SyncMessagesAsync());

        Assert.Equal(2, queue.Count); // still on the radio
        State.SetReady();
        Assert.Equal(2, await radio.SyncMessagesAsync());
        Assert.Empty(queue);
        Assert.Equal(["one", "two"], (await Store.GetMessagesAsync()).Select(m => m.Text).Order());
    }

    [Fact]
    public async Task A_message_the_database_refused_is_kept_on_disk_through_a_restart()
    {
        await ReadyAsync();
        var queue = new ConcurrentQueue<byte[]>();
        var fake = QueuedRadio(queue);
        await using (var client = await ConnectedAsync(fake))
        {
            var radio = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
            await radio.AttachAsync(client, "fake", DateTimeOffset.UtcNow, CancellationToken.None);

            // Gone, but not noticed yet: the message is taken off the radio, and the database refuses it.
            GoAway();
            queue.Enqueue(ChannelMessage(0, "Bob: during the outage"));
            queue.Enqueue(ChannelMessage(0, "Bob: still on the radio"));
            await Assert.ThrowsAnyAsync<Exception>(() => radio.SyncMessagesAsync());

            Assert.Single(queue); // only the one: nothing more is taken once storing fails
            Assert.Single(Directory.GetFiles(Unsaved.Folder, "*.frame"));
            Assert.Equal(1, radio.KeptCount);
        }

        // The API restarts; the database is back.
        ComeBack();
        await using var again = await ConnectedAsync(QueuedRadio(queue));
        var restarted = new MeshRadio(Store, NullLogger<MeshRadio>.Instance, database: State, unsaved: Unsaved);
        await restarted.AttachAsync(again, "fake", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(["during the outage", "still on the radio"], (await Store.GetMessagesAsync()).Select(m => m.Text).Order());
        Assert.Empty(Directory.GetFiles(Unsaved.Folder, "*.frame"));
        Assert.Empty(queue);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting.");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        var root = Path.GetDirectoryName(_folder)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public List<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
