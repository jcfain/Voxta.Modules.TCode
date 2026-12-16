namespace Voxta.Modules.TCode.Models;

/// <summary>
/// A free-form preference note about the user (e.g. "likes twist and pitch",
/// "likes stroking the tip"), saved per user and shared across all characters.
/// Stored by PreferenceMemoryStore as an entry in the user's TCode memory
/// book when the module's pattern-memory setting is enabled.
/// </summary>
public class SavedPreference
{
    /// <summary>Short memorable key, e.g. "twist" or "stroking the tip".</summary>
    public required string Name { get; set; }

    /// <summary>Free-form note text describing the preference.</summary>
    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}