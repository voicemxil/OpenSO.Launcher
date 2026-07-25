using System;
using System.Collections.Generic;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenSO.Launcher.Models;

namespace OpenSO.Launcher.ViewModels;

/// <summary>
/// One money object on the DAILY PAYOUTS card: sprite, name, today's rate, and how it moved since
/// yesterday. Immutable — the card is rebuilt whenever a fresh payout answer arrives.
/// </summary>
public sealed class PayoutItem
{
    public string Name { get; }
    /// <summary>Today's rate as shown ("150%").</summary>
    public string PercentText { get; }
    /// <summary>Day-over-day movement ("+50%" / "-10%"), or empty when the server had no prior day.</summary>
    public string VariationText { get; }
    public bool VariationUp { get; }
    /// <summary>True when there is a movement to show AND it isn't upward — drives the red variant.</summary>
    public bool VariationDown { get; }
    public bool IsBonus { get; }
    /// <summary>Catalog sprite for the object, or null for a key this build doesn't ship art for
    /// (a future server-side object must not blank the whole card).</summary>
    public Bitmap? Icon { get; }

    public PayoutItem(PayoutSkill s)
    {
        Name = s.Name;
        PercentText = s.Percent + "%";
        var hasVariation = s.Variation != null && Math.Abs(s.Variation.Value) >= 0.05;
        VariationText = hasVariation ? (s.Variation!.Value > 0 ? "+" : "") + s.Variation.Value.ToString("0.#") + "%" : "";
        VariationUp = hasVariation && s.VariationUp;
        VariationDown = hasVariation && !s.VariationUp;
        IsBonus = s.IsBonus;
        Icon = LoadIcon(s.Key);
    }

    // One decode per object key for the app's lifetime — the same eight bitmaps are reused across
    // every refresh instead of re-decoding on each poll.
    private static readonly Dictionary<string, Bitmap?> IconCache = new();

    private static Bitmap? LoadIcon(string key)
    {
        // The key is a server-provided string that ends up in a URI — allow only the simple
        // lowercase ids the API defines rather than interpolating it blindly.
        if (string.IsNullOrEmpty(key) || key.Length > 32) return null;
        foreach (var c in key) if (!char.IsAsciiLetterLower(c)) return null;

        lock (IconCache)
        {
            if (IconCache.TryGetValue(key, out var cached)) return cached;
            Bitmap? bmp = null;
            try
            {
                var uri = new Uri($"avares://OpenSO.Launcher/Assets/payouts/{key}.png");
                if (AssetLoader.Exists(uri))
                    using (var s = AssetLoader.Open(uri)) bmp = new Bitmap(s);
            }
            catch { /* missing/corrupt art -> tile renders without a sprite */ }
            IconCache[key] = bmp;
            return bmp;
        }
    }
}
