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

    /// <summary>
    /// Time between searches. MusicBrainz allows about one request a second per address, and
    /// the catalog shares this server's address: Zune pages browsing the marketplace come
    /// first, so OneDrive lookups stay a slow background trickle.
    /// </summary>
    public static TimeSpan Spacing { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long OneDrive lookups pause when MusicBrainz answers busy.</summary>
    public static TimeSpan BusyPause { get; set; } = TimeSpan.FromMinutes(5);

    static readonly SemaphoreSlim s_gate = new(1, 1);
    static DateTime s_next = DateTime.MinValue;

    /// <summary>
    /// Looks a song up and fills in its match. Throws <see cref="MusicBrainzBusyException"/>
    /// (leaving the song as it was) when MusicBrainz is rate limiting: stop for now and try
    /// the rest on the next scan.
    /// </summary>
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
        catch (Exception ex) when (IsBusy(ex) && !ct.IsCancellationRequested)
        {
            song.MatchedAt = null;
            throw new MusicBrainzBusyException(ex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogInformation(ex, "MusicBrainz lookup for {Artist} - {Title} failed", song.Artist, song.Title);
            song.MatchState = OneDriveMatch.Error;
        }
    }

    /// <summary>Waits until the next search may go out.</summary>
    static async Task PaceAsync(CancellationToken ct)
    {
        await s_gate.WaitAsync(ct);
        try
        {
            var wait = s_next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            s_next = DateTime.UtcNow + Spacing;
        }
        finally
        {
            s_gate.Release();
        }
    }

    /// <summary>
    /// HTTP 503 or 429 from MusicBrainz, as the client library or the server's retry handler
    /// ("MusicBrainz still busy after 3 retries") reports it.
    /// </summary>
    internal static bool IsBusy(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.TooManyRequests })
                return true;
            if (e.Message.Contains("busy", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("Service Unavailable", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    async Task<IRecording?> FindAsync(string query, OneDriveItem song, CancellationToken ct)
    {
        await PaceAsync(ct);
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

/// <summary>MusicBrainz is rate limiting; the song was left unmatched for the next scan.</summary>
public sealed class MusicBrainzBusyException(Exception inner) : Exception("MusicBrainz is busy", inner);
