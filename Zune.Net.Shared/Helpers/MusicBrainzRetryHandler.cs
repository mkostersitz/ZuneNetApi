using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    // Added by the private-server deploy.sh; not part of upstream ZuneNetApi.
    public class MusicBrainzRetryHandler : DelegatingHandler
    {
        public MusicBrainzRetryHandler() => InnerHandler = new HttpClientHandler();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                var response = await base.SendAsync(request, cancellationToken);
                var busy = response.StatusCode == HttpStatusCode.ServiceUnavailable || response.StatusCode == (HttpStatusCode)429;
                if (!busy) return response;
                response.Dispose();
                if (attempt == 3)
                    throw new HttpRequestException($"MusicBrainz still busy after {attempt} retries: {request.RequestUri}");
                await Task.Delay(TimeSpan.FromSeconds(2 << attempt), cancellationToken);
            }
        }
    }
}
