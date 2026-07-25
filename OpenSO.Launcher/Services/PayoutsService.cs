using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenSO.Launcher.Models;

namespace OpenSO.Launcher.Services;

/// <summary>
/// Fetches the daily money-object payout rates (GET {api}/userapi/payouts) for the homepage card.
///
/// The endpoint ships with game server v0.4.3, so against an older production server every call 404s —
/// that, any network failure, and an empty rate table (a server whose nightly rebalance has never run)
/// all return null, and the card stays hidden. The moment the server is upgraded the same launcher
/// build starts showing rates: no launcher-side flag, the data's presence is the switch.
///
/// The rates change once a night (and the server caches for 5 minutes), so the caller throttles
/// re-fetches; this service is a single plain GET.
/// </summary>
public sealed class PayoutsService
{
    private readonly LauncherConfig _config;
    // Static like StatusService's client: per-instance HttpClients leak socket handles.
    private static readonly HttpClient Http = CreateClient();

    public PayoutsService(LauncherConfig config) => _config = config;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("OpenSO.Launcher");
        return c;
    }

    private string Api => _config.ApiBaseUrl.TrimEnd('/');

    /// <summary>Today's rates, or null when they can't be had (offline, pre-0.4.3 server, or a server
    /// with no rate history yet). Null simply means "don't show the card".</summary>
    public async Task<DailyPayouts?> GetAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await Http.GetStringAsync($"{Api}/userapi/payouts", ct);
            var payouts = JsonSerializer.Deserialize(json, LauncherJsonContext.Default.DailyPayouts);
            // day 0 / no skills is the server's "nightly task never ran" answer — nothing to show
            if (payouts == null || payouts.Day == 0 || payouts.Skills == null || payouts.Skills.Count == 0)
                return null;
            return payouts;
        }
        catch { return null; } // 404 on a pre-0.4.3 server, offline, malformed — all mean "no card"
    }
}
