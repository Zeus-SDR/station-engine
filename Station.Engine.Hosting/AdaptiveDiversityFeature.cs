// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;

namespace Zeus.Server;

// The client cannot grant itself adaptive processing. Check the live product
// attachment only at a tracking capture boundary, never on the IQ consumer.
internal static class AdaptiveDiversityFeature
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromMilliseconds(350),
        MaxResponseContentBufferSize = 128 * 1024
    };

    internal static bool IsTracking(DiversityCarrierRequest? request, bool? allowAntennaFallback) =>
        allowAntennaFallback == false && request is
        {
            Voice: true, AutoSelectAntenna: true, CarrierHz: null,
            OptimizeAttenuation: false, ReduceNoiseFloor: false
        };

    internal static Task<bool> IsEnabledAsync(ProductAudioRingPort? product, CancellationToken token) =>
        product is null ? Task.FromResult(false) : IsEnabledAsync(product.ActiveProductEndpoint, Client, token);

    internal static async Task<bool> IsEnabledAsync(
        Func<(int Port, string Session)?> activeProduct, HttpClient client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (activeProduct() is not { } endpoint || endpoint.Port is < 1 or > 65535) return false;
        try
        {
            // Status reports the effective feature state (including entitlement)
            // and whether this product still considers its engine attached.
            var bytes = await client.GetByteArrayAsync(
                $"http://127.0.0.1:{endpoint.Port}/product/status", token).ConfigureAwait(false);
            var status = JsonSerializer.Deserialize<ProductStatus>(bytes, JsonSerializerOptions.Web);
            return status is { Attached: true, Features: { } features }
                && features.Any(f => f is { Id: "adaptive-diversity", Enabled: true })
                && activeProduct() == endpoint;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            // Missing or older product, reattachment, timeout or malformed reply.
            // Preserve ordinary voice tracking in every case.
            return false;
        }
    }

    private sealed record ProductStatus(bool Attached, Feature?[]? Features);
    private sealed record Feature(string Id, bool Enabled);
}
