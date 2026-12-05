using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Newznab;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Optimize;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.IndexerTests.RateLimitTests
{
    [TestFixture]
    [NonParallelizable]
    public class CacheOnlyHttpIndexerFixture : CoreTest<Newznab>
    {
        private const string CacheHeader = "X-Search-Cache";
        private readonly MovieSearchCriteria _search = new MovieSearchCriteria
        {
            Movie = new Movie { MovieMetadata = new MovieMetadata { Title = "Movie", TmdbId = 123, Year = 2026 } },
            SceneTitles = new List<string> { "Movie" }
        };

        private OptimizeSettings _previousSettings;
        private IndexerCacheHitRateLimiter _previousLimiter;
        private NewznabSettings _indexerSettings;

        [SetUp]
        public void Setup()
        {
            _previousSettings = OptimizeSettings.Current;
            _previousLimiter = IndexerCacheHitRateLimiter.Shared;
            IndexerCacheHitRateLimiter.Shared = null;
            IndexerRateLimitOptions.Current = new IndexerRateLimitOptions(TimeSpan.Zero, CacheHeader, "HIT", TimeSpan.Zero, true);

            _indexerSettings = new NewznabSettings { BaseUrl = "http://indexer.local/", Categories = new[] { 1 } };
            Mocker.SetConstant<INewznabCapabilitiesProvider>(Mocker.Resolve<NewznabCapabilitiesProvider>());
            Subject.Definition = new IndexerDefinition { Id = 5, Name = "Newznab", Settings = _indexerSettings };
        }

        [TearDown]
        public void RestoreSettings()
        {
            OptimizeSettings.Current = _previousSettings;
            IndexerCacheHitRateLimiter.Shared = _previousLimiter;
        }

        private void WarmCapabilities()
        {
            const string caps = "<caps><limits max=\"60\" default=\"25\"/><searching><search available=\"yes\" supportedParams=\"q\"/>" +
                                "<movie-search available=\"yes\" supportedParams=\"q,tmdbid\"/></searching></caps>";

            Mocker.GetMock<IHttpClient>()
                .Setup(c => c.Get(It.IsAny<HttpRequest>()))
                .Returns((HttpRequest request) => new HttpResponse(request, new HttpHeader(), caps));
            Mocker.Resolve<INewznabCapabilitiesProvider>().GetCapabilities(_indexerSettings);
        }

        private void VerifyNoCooldownChange()
        {
            var status = Mocker.GetMock<IIndexerStatusService>();
            status.Verify(s => s.RecordSuccess(It.IsAny<int>()), Times.Never());
            status.Verify(s => s.RecordFailure(It.IsAny<int>(), It.IsAny<TimeSpan>()), Times.Never());
            status.Verify(s => s.RecordConnectionFailure(It.IsAny<int>()), Times.Never());
        }

        [TestCase("STALE", "1", 9)]
        [TestCase("HIT", null, 9)]
        public async Task should_send_cache_only_header_and_return_results_without_clearing_cooldown(string cacheStatus, string cacheOnlyEcho, int expectedCount)
        {
            WarmCapabilities();
            var feed = ReadAllText("Files/Indexers/Newznab/newznab_indexerflags.xml");
            var responseHeaders = new HttpHeader { { CacheHeader, cacheStatus } };
            if (cacheOnlyEcho != null)
            {
                responseHeaders.Add(IndexerRateLimitOptions.CacheOnlyRequestHeader, cacheOnlyEcho);
            }
            var client = Mocker.GetMock<IHttpClient>();
            client.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request, responseHeaders, feed));
            var previousCount = OptimizeCounters.Read(ref OptimizeCounters.CacheOnlyCooldownQueries);

            using var scope = IndexerCacheOnlyContext.Enter();
            var releases = await Subject.Fetch(_search);

            releases.Should().HaveCount(expectedCount);
            client.Verify(c => c.ExecuteAsync(It.Is<HttpRequest>(request =>
                request.Headers.GetSingleValue(IndexerRateLimitOptions.CacheOnlyRequestHeader) == IndexerRateLimitOptions.CacheOnlyRequestValue)), Times.Once());
            client.Verify(c => c.Get(It.IsAny<HttpRequest>()), Times.Once());
            OptimizeCounters.Read(ref OptimizeCounters.CacheOnlyCooldownQueries).Should().Be(previousCount + 1);
            VerifyNoCooldownChange();
        }

        [TestCase(null, null)]
        [TestCase(" ", null)]
        [TestCase(" , ; ", "1")]
        [TestCase("MISS", null)]
        public async Task should_stop_before_pagination_or_fallback_when_response_has_unconfirmed_cache_status(string status, string cacheOnlyEcho)
        {
            WarmCapabilities();
            const string emptyFeed = "<rss version=\"2.0\"><channel></channel></rss>";
            var responseHeaders = new HttpHeader();
            if (status != null)
            {
                responseHeaders.Add(CacheHeader, status);
            }
            if (cacheOnlyEcho != null)
            {
                responseHeaders.Add(IndexerRateLimitOptions.CacheOnlyRequestHeader, cacheOnlyEcho);
            }
            var client = Mocker.GetMock<IHttpClient>();
            client.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request, responseHeaders, emptyFeed));

            using var scope = IndexerCacheOnlyContext.Enter();
            (await Subject.Fetch(_search)).Should().BeEmpty();

            client.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Once());
            VerifyNoCooldownChange();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public async Task should_accept_cache_only_miss_when_proxy_echoes_cache_only_header()
        {
            WarmCapabilities();
            const string emptyFeed = "<rss version=\"2.0\"><channel></channel></rss>";
            var responseHeaders = new HttpHeader
            {
                { CacheHeader, "CACHE-ONLY-MISS" },
                { IndexerRateLimitOptions.CacheOnlyRequestHeader, IndexerRateLimitOptions.CacheOnlyRequestValue }
            };
            var client = Mocker.GetMock<IHttpClient>();
            client.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) => new HttpResponse(request, responseHeaders, emptyFeed));

            using var scope = IndexerCacheOnlyContext.Enter();
            (await Subject.Fetch(_search)).Should().BeEmpty();

            client.Verify(c => c.ExecuteAsync(It.Is<HttpRequest>(request =>
                request.Headers.GetSingleValue(IndexerRateLimitOptions.CacheOnlyRequestHeader) == IndexerRateLimitOptions.CacheOnlyRequestValue)), Times.Exactly(2));
            VerifyNoCooldownChange();
            ExceptionVerification.ExpectedWarns(0);
        }

        [TestCase(HttpStatusCode.ServiceUnavailable)]
        [TestCase(HttpStatusCode.TooManyRequests)]
        public async Task should_leave_cooldown_unchanged_on_http_error(HttpStatusCode status)
        {
            WarmCapabilities();
            var client = Mocker.GetMock<IHttpClient>();
            client.Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .Returns((HttpRequest request) =>
                {
                    var response = new HttpResponse(request, new HttpHeader(), "Unavailable", status);
                    return Task.FromException<HttpResponse>(status == HttpStatusCode.TooManyRequests
                        ? new TooManyRequestsException(request, response)
                        : new HttpException(request, response));
                });

            using var scope = IndexerCacheOnlyContext.Enter();
            (await Subject.Fetch(_search)).Should().BeEmpty();

            VerifyNoCooldownChange();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public async Task should_leave_cooldown_unchanged_on_connection_failure()
        {
            WarmCapabilities();
            Mocker.GetMock<IHttpClient>().Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ThrowsAsync(new WebException("DNS is unavailable", WebExceptionStatus.NameResolutionFailure));

            using var scope = IndexerCacheOnlyContext.Enter();
            (await Subject.Fetch(_search)).Should().BeEmpty();

            VerifyNoCooldownChange();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public async Task should_skip_cache_only_search_when_capabilities_are_uncached()
        {
            var client = Mocker.GetMock<IHttpClient>();

            using var scope = IndexerCacheOnlyContext.Enter();
            (await Subject.Fetch(_search)).Should().BeEmpty();

            client.Verify(c => c.Get(It.IsAny<HttpRequest>()), Times.Never());
            client.Verify(c => c.ExecuteAsync(It.IsAny<HttpRequest>()), Times.Never());
            VerifyNoCooldownChange();
        }
    }
}
