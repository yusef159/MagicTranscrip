namespace VoiceTyper.Models;

public class WordUsageSnapshot
{
    public int TodayWords { get; init; }
    public int CurrentMonthWords { get; init; }
    public int OneYearWords { get; init; }
    public int WordsPerMinute { get; init; }
    public IReadOnlyList<PromptHistoryEntry> PromptHistory { get; init; } = Array.Empty<PromptHistoryEntry>();
}
