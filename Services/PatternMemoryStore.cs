using System.Text.Json;
using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Model;
using Voxta.Abstractions.Repositories;
using Voxta.Abstractions.Security;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Services;

/// <summary>
/// Store of saved motion patterns, backed by Voxta's own memory books — the
/// storage pattern modules are documented to use (MemoryBook.ModuleKey +
/// GetByModuleKeyAsync, no id file). Each pattern is one pinned memory item
/// whose text is a readable header line followed by the pattern's JSON.
///
/// Patterns are scoped per user by default ("TCode:patterns:{userId}", one book
/// shared across all characters), since a pattern is a recipe for how the user
/// likes to be moved. When the per-character option is on, they are scoped per
/// character instead ("TCode:patterns:{characterId}", one book per character).
///
/// Writes go through the user's unit of work (IUserContexts.ForUserAsync →
/// CreateUnitOfWork), so patterns live in Voxta's database with the user's
/// other data, are covered by Voxta's backups, and can be deleted by the user
/// like any other memory. Nothing is ever written unless the module's
/// pattern-memory setting is enabled. The store never throws: failures are
/// logged and reported as false / empty.
/// </summary>
public class PatternMemoryStore(
    IUserContexts userContexts,
    ILogger<PatternMemoryStore> logger
)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <summary>
    /// The module key a pattern book is filed under (prefixed with the module's
    /// name, by convention). Per user when patterns are global, per character
    /// when they are scoped per character.
    /// </summary>
    private static string ModuleKey(Guid userId, Guid characterId, bool perCharacter) =>
        perCharacter ? $"TCode:patterns:{characterId}" : $"TCode:patterns:{userId}";

    /// <summary>
    /// A human-readable book name, so the library entry says which character it
    /// belongs to (per-character mode) or that it is shared (global mode).
    /// </summary>
    private static string BookName(string? characterName, bool perCharacter) =>
        perCharacter && !string.IsNullOrWhiteSpace(characterName)
            ? $"TCode motion patterns — {characterName}"
            : "TCode motion patterns";

    /// <summary>
    /// A human-readable book description, matching the chosen scope.
    /// </summary>
    private static string BookDescription(bool perCharacter) =>
        perCharacter
            ? "Motion patterns saved by the TCode module for one character. Each entry is a saved pattern; the TCode module manages them."
            : "Motion patterns saved by the TCode module for {{ user }}, shared across all characters. Each entry is a saved pattern; the TCode module manages them.";

    /// <summary>
    /// All patterns saved for the user (global mode) or a character
    /// (per-character mode), oldest first. Empty when there is no book yet,
    /// nothing is saved, or the store could not be reached.
    /// </summary>
    public async Task<List<SavedPattern>> LoadAsync(
        Guid userId, Guid characterId, bool perCharacter
    )
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot load TCode patterns", userId
                );
                return [];
            }

            await using var uow = context.CreateUnitOfWork();
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(
                ModuleKey(userId, characterId, perCharacter), CancellationToken.None
            );
            if (book == null)
                return [];

            var items = await uow.MemoryItems.GetAsync(
                book.Id, MemoryItemsQuery.Live, CancellationToken.None
            );

            var patterns = new List<SavedPattern>();
            foreach (var item in items)
            {
                var pattern = ParsePattern(item.Text);
                if (pattern != null)
                    patterns.Add(pattern);
            }

            patterns.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
            return patterns;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Could not load saved TCode patterns for user {UserId} (character {CharacterId})",
                userId, characterId
            );
            return [];
        }
    }

    /// <summary>
    /// Add a pattern, replacing any existing one with the same name
    /// (case-insensitive). Returns false when the write failed.
    /// </summary>
    public async Task<bool> AddAsync(
        Guid userId,
        Guid characterId,
        SavedPattern pattern,
        bool perCharacter,
        string? characterName = null,
        Guid? sourceChatId = null
    )
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot save TCode pattern", userId
                );
                return false;
            }

            await using var uow = context.CreateUnitOfWork();
            var key = ModuleKey(userId, characterId, perCharacter);
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(key, CancellationToken.None);
            if (book == null)
            {
                book = new MemoryBook
                {
                    Id = PrivateHandleId.New(),
                    UserId = userId,
                    Name = BookName(characterName, perCharacter),
                    Description = BookDescription(perCharacter),
                    ModuleKey = key,
                    ExplicitContent = true,
                    Creator = "TCode",
                };
                await uow.MemoryBooks.CreateAsync(book);
            }

            // Replacing: drop any existing entry with the same name first.
            var existing = await uow.MemoryItems.GetAsync(
                book.Id, MemoryItemsQuery.Live, CancellationToken.None
            );
            foreach (var item in existing)
            {
                var existingPattern = ParsePattern(item.Text);
                if (existingPattern != null
                    && existingPattern.Name.Equals(pattern.Name, StringComparison.OrdinalIgnoreCase))
                {
                    await uow.MemoryItems.RemoveAsync(book.Id, item.Id, CancellationToken.None);
                }
            }

            await uow.MemoryItems.AddAsync(new MemoryItem
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                MemoryBookId = book.Id,
                Keywords = pattern.Keywords.Count > 0 ? [.. pattern.Keywords] : null,
                Text = BuildItemText(pattern),
                // Pinned: kept in recall by hand, so nothing can absorb or
                // supersede it. Validated: the user confirmed they liked it.
                Pinned = true,
                Validated = true,
                CreatedAt = pattern.CreatedAt == default
                    ? DateTimeOffset.UtcNow
                    : new DateTimeOffset(pattern.CreatedAt, TimeSpan.Zero),
                LastUpdated = DateTimeOffset.UtcNow,
                SourceChatId = sourceChatId,
            });

            await uow.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation(
                "Saved TCode pattern '{Name}' for user {UserId} (character {CharacterId}, perCharacter={PerCharacter})",
                pattern.Name, userId, characterId, perCharacter
            );
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save TCode pattern '{Name}'", pattern.Name);
            return false;
        }
    }

    /// <summary>
    /// Delete a pattern by name (case-insensitive). Returns false when no
    /// pattern with that name exists or the write failed.
    /// </summary>
    public async Task<bool> DeleteAsync(
        Guid userId, Guid characterId, string name, bool perCharacter
    )
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot delete TCode pattern", userId
                );
                return false;
            }

            await using var uow = context.CreateUnitOfWork();
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(
                ModuleKey(userId, characterId, perCharacter), CancellationToken.None
            );
            if (book == null)
                return false;

            var items = await uow.MemoryItems.GetAsync(
                book.Id, MemoryItemsQuery.Live, CancellationToken.None
            );
            foreach (var item in items)
            {
                var existing = ParsePattern(item.Text);
                if (existing != null && existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    await uow.MemoryItems.RemoveAsync(book.Id, item.Id, CancellationToken.None);
                    await uow.SaveChangesAsync(CancellationToken.None);
                    logger.LogInformation(
                        "Deleted TCode pattern '{Name}' for user {UserId} (character {CharacterId})",
                        name, userId, characterId
                    );
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete TCode pattern '{Name}'", name);
            return false;
        }
    }

    /// <summary>
    /// The item text: a readable header line (what a person — or Voxta's own
    /// recall — would want to see) followed by the pattern's JSON payload.
    /// </summary>
    private static string BuildItemText(SavedPattern pattern)
    {
        var header = $"Motion pattern \"{pattern.Name}\"";
        if (!string.IsNullOrWhiteSpace(pattern.Description))
            header += $" — {pattern.Description}";
        return header + "\n" + JsonSerializer.Serialize(pattern, JsonOptions);
    }

    /// <summary>
    /// Parse the JSON payload out of an item's text; null when the text is not
    /// a TCode pattern (or the payload is corrupt), so stray entries in the
    /// book are skipped instead of breaking the list. The JSON is always the
    /// item's last line (the serializer never emits raw newlines); the first
    /// brace is a fallback for hand-edited entries.
    /// </summary>
    private static SavedPattern? ParsePattern(string text)
    {
        var candidates = new List<int>();
        var lastNl = text.LastIndexOf('\n');
        if (lastNl >= 0 && lastNl + 1 < text.Length)
            candidates.Add(lastNl + 1);
        var brace = text.IndexOf('{');
        if (brace >= 0 && !candidates.Contains(brace))
            candidates.Add(brace);

        foreach (var start in candidates)
        {
            try
            {
                var pattern = JsonSerializer.Deserialize<SavedPattern>(text[start..], JsonOptions);
                if (pattern != null)
                    return pattern;
            }
            catch (JsonException)
            {
                // Not valid JSON from here; try the next candidate.
            }
        }

        return null;
    }
}
