using System;
using System.Collections.Generic;

namespace OpenSO.Launcher.Models;

/// <summary>
/// The server's daily money-object payout rates — GET {api}/userapi/payouts, the launcher-facing
/// projection of the nightly JobBalanceTask rebalance. Mirrors the server's PayoutsModel: the
/// production server only gains the endpoint with game v0.4.3, so the launcher treats "unreachable
/// or 404" as "no data" and hides the card (see PayoutsService).
/// </summary>
public class DailyPayouts
{
    /// <summary>Day the rates were generated, in days since the unix epoch (raw DB value).</summary>
    public int Day { get; set; }
    /// <summary>Same day as a UTC date, precomputed by the server.</summary>
    public DateTime? Date { get; set; }
    public List<PayoutSkill> Skills { get; set; } = new();
    /// <summary>Display name of the object with tonight's extra boost, or null when none was picked.</summary>
    public string? BonusSkill { get; set; }
}

public class PayoutSkill
{
    /// <summary>Stable machine id ("easel", "telemarketing", …) — this is what the sprite asset and any
    /// UI logic key off; <see cref="Name"/> is display-only.</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Raw payout multiplier; 1.0 is the baseline rate.</summary>
    public double Multiplier { get; set; }
    /// <summary>The multiplier as a whole-number percentage (150 = pays 150%).</summary>
    public int Percent { get; set; }
    /// <summary>Percent change vs the previous day, or null when there is no prior day to compare.</summary>
    public double? Variation { get; set; }
    public bool VariationUp { get; set; }
    /// <summary>True for the object the nightly rebalance singled out for an extra boost.</summary>
    public bool IsBonus { get; set; }
}
