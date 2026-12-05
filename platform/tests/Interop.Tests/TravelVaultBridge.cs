using HomeTracker.Platform.Lists.Sync.Tests;
using Tv = TravelVault;

namespace HomeTracker.Platform.Interop.Tests;

/// <summary>Travel Vault's relay interface over the shared in-memory relay, so both apps' phones meet on it.</summary>
internal sealed class TvRelay(InMemoryRelay relay) : Tv.Core.Relay.IRelay, Tv.Core.Relay.IRelayFactory
{
    public Tv.Core.Relay.IRelay For(string serverUrl) => this;

    public Task<string> PublishAsync(string topic, string text, CancellationToken cancellationToken = default) =>
        relay.PublishAsync(topic, text, cancellationToken);

    public Task<string> PublishFileAsync(string topic, byte[] file, string text, CancellationToken cancellationToken = default) =>
        relay.PublishFileAsync(topic, file, text, cancellationToken);

    public async Task<IReadOnlyList<Tv.Core.Relay.RelayMessage>> FetchAsync(string topic, string? since, CancellationToken cancellationToken = default) =>
        (await relay.FetchAsync(topic, since, cancellationToken)).Select(m => new Tv.Core.Relay.RelayMessage(m.Id, m.Time, m.Text, m.AttachmentUrl)).ToList();

    public Task<byte[]> DownloadAsync(Uri attachmentUrl, CancellationToken cancellationToken = default) =>
        relay.DownloadAsync(attachmentUrl, cancellationToken);
}
