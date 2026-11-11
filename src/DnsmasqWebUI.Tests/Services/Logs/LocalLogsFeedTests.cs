using DnsmasqWebUI.Infrastructure.Services.Logs;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Logs;

namespace DnsmasqWebUI.Tests.Services.Logs;

public sealed class LocalLogsFeedTests
{
    [Fact]
    public async Task PublishAsync_FansOutTheSameUpdateToIndependentSubscribers()
    {
        var feed = new LocalLogsFeed();
        await using var first = feed.Subscribe(LocalLogsStream.Application);
        await using var second = feed.Subscribe(LocalLogsStream.Application);
        await using var firstReader = first.ReadAllAsync().GetAsyncEnumerator();
        await using var secondReader = second.ReadAllAsync().GetAsyncEnumerator();

        await feed.PublishAsync(LocalLogsStream.Application, new LogsUpdatePayload("append", "one\n"));

        Assert.True(await firstReader.MoveNextAsync());
        Assert.True(await secondReader.MoveNextAsync());
        Assert.Equal("one\n", firstReader.Current.Content);
        Assert.Equal("one\n", secondReader.Current.Content);
    }

    [Fact]
    public async Task PublishAsync_WhenSubscriberFallsBehind_RequestsItsOwnResynchronization()
    {
        var feed = new LocalLogsFeed();
        await using var slow = feed.Subscribe(LocalLogsStream.Dnsmasq);
        await using var reader = slow.ReadAllAsync().GetAsyncEnumerator();

        for (var i = 0; i < 65; i++)
            await feed.PublishAsync(LocalLogsStream.Dnsmasq, new LogsUpdatePayload("append", $"{i}\n"));

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("resync", reader.Current.Mode);
        Assert.Empty(reader.Current.Content);
    }
}
