namespace Voxta.Modules.TCode.Models;

/// <summary>
/// A motion pattern saved for later recall, scoped to one character.
/// Stored by PatternMemoryStore as an entry in the character's TCode memory
/// book (Voxta's memory-book system) when the module's pattern-memory
/// setting is enabled.
/// </summary>
public class SavedPattern
{
    /// <summary>Short memorable name, e.g. "slow deep twist".</summary>
    public required string Name { get; set; }

    /// <summary>Words that should bring this pattern to mind.</summary>
    public List<string> Keywords { get; set; } = [];

    /// <summary>One short line describing the feel of the pattern.</summary>
    public string Description { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Channel full name (e.g. "stroke", "twist") to its saved parameters,
    /// all as 0-100 percentages — the same values the stroke tool takes.
    /// </summary>
    public Dictionary<string, SavedChannelPattern> Channels { get; set; } = new();
}

/// <summary>
/// One channel's slice of a saved pattern, as 0-100 percentages.
/// </summary>
public class SavedChannelPattern
{
    public int Range { get; set; }
    public int Position { get; set; }
    public int Speed { get; set; }
    public int Phase { get; set; }
}