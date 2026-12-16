using System.Text.Json;
using Microsoft.Extensions.Logging;
using Voxta.Abstractions.Model;
using Voxta.Abstractions.Repositories;
using Voxta.Abstractions.Security;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Services;

/// <summary>
/// Per-user store of free-form preference notes (e.g. "likes twist and pitch"),
/// backed by Voxta's memory books — the same storage pattern modules are
/// documented to use (MemoryBook.ModuleKey + GetByModuleKeyAsync). One
/// module-owned book per user ("TCode:preferences:{userId}"); each note is one
/// pinned memory item whose text is a readable header line followed by the
/// note's JSON. Unlike saved motion patterns, notes are per user and shared
/// across all characters, because physical preferences belong to the user,
/// not to a roleplay.
///
/// Writes go through the user's unit of work (IUserContexts.ForUserAsync →
/// CreateUnitOfWork), so notes live in Voxta's database with the user's other
/// data, are covered by Voxta's backups, and can be edited or deleted by the
/// user in the memory UI like any other memory. Nothing is ever written unless
/// the module's pattern-memory setting is enabled. The store never throws:
/// failures are logged and reported as false / empty.
/// </summary>
public class PreferenceMemoryStore(
    IUserContexts userContexts,
    ILogger<PreferenceMemoryStore> logger
)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <summary>The module key a user's preference book is filed under.</summary>
    private static string ModuleKey(Guid userId) => $"TCode:preferences:{userId}";

    /// <summary>
    /// All preference notes saved for a user, oldest first. Empty when there is
    /// no book yet, nothing is saved, or the store could not be reached.
    /// </summary>
    public async Task<List<SavedPreference>> LoadAsync(Guid userId)
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot load TCode preferences", userId
                );
                return [];
            }

            await using var uow = context.CreateUnitOfWork();
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(
                ModuleKey(userId), CancellationToken.None
            );
            if (book == null)
                return [];

            var items = await uow.MemoryItems.GetAsync(
                book.Id, MemoryItemsQuery.Live, CancellationToken.None
            );

            var notes = new List<SavedPreference>();
            foreach (var item in items)
            {
                var note = ParsePreference(item.Text);
                if (note != null)
                    notes.Add(note);
            }

            notes.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
            return notes;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Could not load saved TCode preferences for user {UserId}", userId
            );
            return [];
        }
    }

    /// <summary>
    /// Add or update a preference note, replacing any existing note with the
    /// same name (case-insensitive). Returns false when the write failed.
    /// </summary>
    public async Task<bool> AddAsync(
        Guid userId,
        SavedPreference note,
        Guid? sourceChatId = null
    )
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot save TCode preference", userId
                );
                return false;
            }

            await using var uow = context.CreateUnitOfWork();
            var key = ModuleKey(userId);
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(key, CancellationToken.None);
            if (book == null)
            {
                book = new MemoryBook
                {
                    Id = PrivateHandleId.New(),
                    UserId = userId,
                    Name = "TCode user preferences",
                    Description =
                        "Free-form preference notes saved by the TCode module for one user. " +
                        "Each entry is a note about what the user likes; the TCode module manages them.",
                    ModuleKey = key,
                    ExplicitContent = false,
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
                var existingNote = ParsePreference(item.Text);
                if (existingNote != null
                    && existingNote.Name.Equals(note.Name, StringComparison.OrdinalIgnoreCase))
                {
                    await uow.MemoryItems.RemoveAsync(book.Id, item.Id, CancellationToken.None);
                }
            }

            await uow.MemoryItems.AddAsync(new MemoryItem
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                MemoryBookId = book.Id,
                Text = BuildItemText(note),
                // Pinned: kept in recall by hand, so nothing can absorb or
                // supersede it. Validated: the user stated the preference.
                Pinned = true,
                Validated = true,
                CreatedAt = note.CreatedAt == default
                    ? DateTimeOffset.UtcNow
                    : new DateTimeOffset(note.CreatedAt, TimeSpan.Zero),
                LastUpdated = DateTimeOffset.UtcNow,
                SourceChatId = sourceChatId,
            });

            await uow.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation(
                "Saved TCode preference '{Name}' for user {UserId}",
                note.Name, userId
            );
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save TCode preference '{Name}'", note.Name);
            return false;
        }
    }

    /// <summary>
    /// Delete a preference note by name (case-insensitive). Returns false when
    /// no note with that name exists or the write failed.
    /// </summary>
    public async Task<bool> DeleteAsync(Guid userId, string name)
    {
        try
        {
            var context = await userContexts.ForUserAsync(userId, CancellationToken.None);
            if (context == null)
            {
                logger.LogWarning(
                    "No user context for {UserId}; cannot delete TCode preference", userId
                );
                return false;
            }

            await using var uow = context.CreateUnitOfWork();
            var book = await uow.MemoryBooks.GetByModuleKeyAsync(
                ModuleKey(userId), CancellationToken.None
            );
            if (book == null)
                return false;

            var items = await uow.MemoryItems.GetAsync(
                book.Id, MemoryItemsQuery.Live, CancellationToken.None
            );
            foreach (var item in items)
            {
                var existing = ParsePreference(item.Text);
                if (existing != null && existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    await uow.MemoryItems.RemoveAsync(book.Id, item.Id, CancellationToken.None);
                    await uow.SaveChangesAsync(CancellationToken.None);
                    logger.LogInformation(
                        "Deleted TCode preference '{Name}' for user {UserId}",
                        name, userId
                    );
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete TCode preference '{Name}'", name);
            return false;
        }
    }

    /// <summary>
    /// The item text: a readable header line (what a person — or Voxta's own
    /// recall — would want to see, and what stays editable by hand) followed
    /// by the note's JSON payload.
    /// </summary>
    private static string BuildItemText(SavedPreference note)
    {
        var header = $"Preference \"{note.Name}\"";
        if (!string.IsNullOrWhiteSpace(note.Note))
            header += $" — {note.Note}";
        return header + "\n" + JsonSerializer.Serialize(note, JsonOptions);
    }

    /// <summary>
    /// Parse the JSON payload out of an item's text; null when the text is not
    /// a TCode preference (or the payload is corrupt), so stray entries in the
    /// book are skipped instead of breaking the list. The JSON is always the
    /// item's last line (the serializer never emits raw newlines); the first
    /// brace is a fallback for hand-edited entries.
    /// </summary>
    private static SavedPreference? ParsePreference(string text)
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
                var note = JsonSerializer.Deserialize<SavedPreference>(text[start..], JsonOptions);
                if (note != null)
                    return note;
            }
            catch (JsonException)
            {
                // Not valid JSON from here; try the next candidate.
            }
        }

        return null;
    }
}