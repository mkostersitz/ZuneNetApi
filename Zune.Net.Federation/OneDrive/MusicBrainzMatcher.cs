using System.Text;
using MetaBrainz.MusicBrainz.Interfaces.Entities;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Helpers;

namespace Zune.Net.Federation.OneDrive;

/// <summary>
/// Finds the MusicBrainz recording for a OneDrive song from its tags, so the song can be
/// listed (and downloaded) as owned in Zune's purchase history. Downloads themselves match
/// by artist and title, so a near miss here only affects that list.
/// </summary>
public class MusicBrainzMatcher(ILogger<MusicBrainzMatcher> log)
{
    /// <summary>MusicBrainz search scores run 0-100; below this the hit is probably another song.</summary>
    public const int MinScore = 85;

    public virtual async Task MatchAsync(OneDriveItem song, CancellationToken ct)
    {
        song.MatchedAt = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(song.Title) || string.IsNullOrWhiteSpace(song.Artist ?? song.AlbumArtist))
        {
            song.MatchState = OneDriveMatch.Skipped;
            return;
        }

        try
        {
            string artist = song.Artist ?? song.AlbumArtist!;
            string baseQuery = $"recording:{Quote(song.Title!)} AND artist:{Quote(artist)}";
            IRecording? best = null;
            if (!string.IsNullOrWhiteSpace(song.Album))
                best = await FindAsync($"{baseQuery} AND release:{Quote(song.Album!)}", song, ct);
            best ??= await FindAsync(baseQuery, song, ct);

            if (best == null)
            {
                song.MatchState = OneDriveMatch.NotFound;
                return;
            }

            song.MatchState = OneDriveMatch.Matched;
            song.RecordingId = best.Id;
            var credit = best.ArtistCredit?.FirstOrDefault();
            song.ArtistId = credit?.Artist?.Id;
            song.ArtistName = credit?.Artist?.Name ?? credit?.Name;
            string album = SongMatcher.Normalize(song.Album);
            var release = best.Releases?.FirstOrDefault(r => album.Length > 0 && SongMatcher.Normalize(r.Title) == album)
                ?? best.Releases?.FirstOrDefault();
            song.ReleaseId = release?.Id;
            song.ReleaseTitle = release?.Title;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogInformation(ex, "MusicBrainz lookup for {Artist} - {Title} failed", song.Artist, song.Title);
            song.MatchState = OneDriveMatch.Error;
        }
    }

    async Task<IRecording?> FindAsync(string query, OneDriveItem song, CancellationToken ct)
    {
        var results = await MusicBrainz._query.FindRecordingsAsync(query, limit: 10, simple: false, cancellationToken: ct);
        string wantTitle = SongMatcher.Normalize(song.Title);
        string wantArtist = SongMatcher.Normalize(song.Artist ?? song.AlbumArtist);
        return results.Results
            .Where(r => r.Score >= MinScore && r.Item != null)
            .Select(r => r.Item)
            // The search is fuzzy: insist on the same title and artist the downloads match on.
            .Where(r => SongMatcher.TitleKeys(r.Title).Intersect(SongMatcher.TitleKeys(song.Title)).Any()
                || SongMatcher.Normalize(r.Title) == wantTitle)
            .Where(r => r.ArtistCredit == null || r.ArtistCredit.Any(c =>
                SongMatcher.SameArtist(wantArtist, SongMatcher.Normalize(c.Artist?.Name ?? c.Name))))
            .OrderBy(r => song.DurationMs > 0 && r.Length is { } len
                ? Math.Abs(len.TotalMilliseconds - song.DurationMs) : 0)
            .FirstOrDefault();
    }

    /// <summary>A Lucene phrase: quotes and backslashes escaped.</summary>
    internal static string Quote(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in text)
        {
            if (c is '"' or '\\')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('"').ToString();
    }
}
