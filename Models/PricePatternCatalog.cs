namespace apiplatform.Models;

public sealed record PricePatternDefinition(
    string Key, string Slug, string Name, string Category, string Tone, string? SqlColumn, bool IsGexDerived);

public static class PricePatternCatalog
{
    public static readonly IReadOnlyList<PricePatternDefinition> All =
    [
        new("has_head_and_shoulders", "h&s", "Head & shoulders", "Reversal patterns", "bear", "has_head_and_shoulders", false),
        new("has_inverse_head_and_shoulders", "inverse-h&s", "Inverse head & shoulders", "Reversal patterns", "bull", "has_inverse_head_and_shoulders", false),
        new("has_cup_and_handle", "cup-and-handle", "Cup & handle", "Reversal patterns", "bull", "has_cup_and_handle", false),
        new("has_inverse_cup_and_handle", "inverse-cup-and-handle", "Inverse cup & handle", "Reversal patterns", "bear", "has_inverse_cup_and_handle", false),
        new("has_channel", "channel", "Price channel", "Continuation patterns", "neutral", "has_channel", false),
        new("has_wedge", "wedge", "Wedge", "Continuation patterns", "neutral", "has_wedge", false),
        new("has_flag", "flag", "Bull / bear flag", "Continuation patterns", "neutral", "has_flag", false),
        new("has_uptrend", "uptrend", "Uptrend", "Trend structure", "bull", "has_uptrend", false),
        new("has_downtrend", "downtrend", "Downtrend", "Trend structure", "bear", "has_downtrend", false),
        new("has_neutral_trend", "neutral-trend", "Neutral / range", "Trend structure", "neutral", "has_neutral_trend", false),
        new("has_rsi_bullish_divergence", "rsi-bullish-divergence", "RSI bullish divergence", "RSI divergence", "bull", "has_rsi_bullish_divergence", false),
        new("has_rsi_bearish_divergence", "rsi-bearish-divergence", "RSI bearish divergence", "RSI divergence", "bear", "has_rsi_bearish_divergence", false),
        new("price_below_put_wall", "price-below-put-wall", "Price below put wall", "Options gamma walls", "bear", null, true),
        new("price_above_call_wall", "price-above-call-wall", "Price above call wall", "Options gamma walls", "bull", null, true)
    ];

    public static PricePatternDefinition? Find(string? keyOrSlug) =>
        All.FirstOrDefault(item =>
            string.Equals(item.Key, keyOrSlug, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Slug, keyOrSlug, StringComparison.OrdinalIgnoreCase));
}
