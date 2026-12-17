using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    public static partial class MusicBrainz
    {
        // One page of search results. The Zune HD searches artists, albums and songs at the
        // same time (chunkSize=50 each); paging through 40 results took two MusicBrainz
        // requests per search, and MusicBrainz answered "busy" often enough that searches
        // failed with 500 after ~15 s.
        public const int SearchPageSize = 25;

        // Runs a search request; if MusicBrainz stays busy or unreachable, returns no results
        // so the client shows an empty list instead of an error.
        private static IReadOnlyList<T> FindPage<T>(Func<IReadOnlyList<T>> find)
        {
            try
            {
                return find();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       or MetaBrainz.Common.HttpError)
            {
                Console.Error.WriteLine($"MusicBrainz search failed: {ex.Message}");
                return Array.Empty<T>();
            }
        }
    }
}
