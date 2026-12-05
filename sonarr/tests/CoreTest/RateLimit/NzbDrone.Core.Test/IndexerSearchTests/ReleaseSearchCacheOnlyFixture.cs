using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.DataAugmentation.Scene;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.IndexerSearchTests
{
    [TestFixture]
    [NonParallelizable]
    public class ReleaseSearchCacheOnlyFixture : CoreTest<ReleaseSearchService>
    {
        private Episode _episode;
        private ConcurrentBag<(int Id, bool CacheOnly)> _calls;
        private List<ReleaseInfo> _reports;

        [SetUp]
        public void Setup()
        {
            var series = new Series { Id = 1, Title = "Series", Tags = new HashSet<int> { 3 } };
            _episode = new Episode { SeriesId = series.Id, SeasonNumber = 1, EpisodeNumber = 1 };
            _calls = new ConcurrentBag<(int, bool)>();
            Mocker.GetMock<ISeriesService>().Setup(s => s.GetSeries(series.Id)).Returns(series);
            Mocker.GetMock<ISceneMappingService>().Setup(s => s.FindByTvdbId(It.IsAny<int>())).Returns(new List<SceneMapping>());
            Mocker.GetMock<IMakeDownloadDecision>()
                .Setup(m => m.GetSearchDecision(It.IsAny<List<ReleaseInfo>>(), It.IsAny<SearchCriteriaBase>()))
                .Callback((List<ReleaseInfo> reports, SearchCriteriaBase _) => _reports = reports)
                .Returns(new List<DownloadDecision>());
        }

        [TearDown]
        public void TearDown()
        {
            IndexerRateLimitOptions.Current = null;
        }

        private static void Configure(bool enabled, string header = "X-Search-Cache")
        {
            IndexerRateLimitOptions.Current = new IndexerRateLimitOptions(
                IndexerRateLimitOptions.StockRateLimit, header, null, IndexerRateLimitOptions.GrabRateLimit, enabled);
        }

        private IIndexer GivenIndexer(int id, params int[] tags)
        {
            var indexer = new Mock<IIndexer>();
            indexer.SetupGet(i => i.Definition).Returns(new IndexerDefinition { Id = id, Tags = tags.ToHashSet() });
            indexer.Setup(i => i.Fetch(It.IsAny<SingleEpisodeSearchCriteria>()))
                .Returns(async () =>
                {
                    var before = IndexerCacheOnlyContext.IsActive;
                    await Task.Yield();
                    _calls.Add((id, before));
                    _calls.Add((id, IndexerCacheOnlyContext.IsActive));
                    return new[] { new ReleaseInfo { IndexerId = id } };
                });
            return indexer.Object;
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task should_search_tagged_blocked_indexers_alongside_active_indexers(bool interactive)
        {
            Configure(true);
            var active = GivenIndexer(1);
            var blocked = GivenIndexer(2, 3);
            var mismatchedActive = GivenIndexer(3, 4);
            var mismatchedBlocked = GivenIndexer(4, 4);
            var activeIndexers = new List<IIndexer> { active, mismatchedActive };
            var allIndexers = new List<IIndexer> { GivenIndexer(1), blocked, GivenIndexer(2, 3), mismatchedActive, mismatchedBlocked };
            var factory = Mocker.GetMock<IIndexerFactory>();

            if (interactive)
            {
                factory.Setup(f => f.InteractiveSearchEnabled(true)).Returns(activeIndexers);
                factory.Setup(f => f.InteractiveSearchEnabled(false)).Returns(allIndexers);
            }
            else
            {
                factory.Setup(f => f.AutomaticSearchEnabled(true)).Returns(activeIndexers);
                factory.Setup(f => f.AutomaticSearchEnabled(false)).Returns(allIndexers);
            }

            await Subject.EpisodeSearch(_episode, interactive, interactive);

            _calls.Should().BeEquivalentTo(new[] { (1, false), (1, false), (2, true), (2, true) });
            _reports.Select(r => r.IndexerId).Should().BeEquivalentTo(new[] { 1, 2 });
            IndexerCacheOnlyContext.IsActive.Should().BeFalse();
            _episode.LastSearchTime.Should().NotBeNull();
            Mocker.GetMock<IEpisodeService>().Verify(s => s.UpdateLastSearchTime(It.IsAny<List<Episode>>()), Times.Once());
        }

        [Test]
        public async Task should_preserve_last_search_time_when_all_indexers_are_blocked()
        {
            Configure(true);
            var lastSearchTime = DateTime.UtcNow.AddDays(-1);
            _episode.LastSearchTime = lastSearchTime;
            var factory = Mocker.GetMock<IIndexerFactory>();
            factory.Setup(f => f.AutomaticSearchEnabled(true)).Returns(new List<IIndexer>());
            factory.Setup(f => f.AutomaticSearchEnabled(false)).Returns(new List<IIndexer> { GivenIndexer(2) });

            await Subject.EpisodeSearch(_episode, false, false);

            _calls.Should().BeEquivalentTo(new[] { (2, true), (2, true) });
            _episode.LastSearchTime.Should().Be(lastSearchTime);
            Mocker.GetMock<IEpisodeService>().Verify(s => s.UpdateLastSearchTime(It.IsAny<List<Episode>>()), Times.Never());
        }

        [TestCase(false, "X-Search-Cache")]
        [TestCase(true, null)]
        public async Task should_use_stock_dispatch_when_cache_only_cannot_be_used(bool enabled, string header)
        {
            Configure(enabled, header);
            var factory = Mocker.GetMock<IIndexerFactory>();
            factory.Setup(f => f.AutomaticSearchEnabled(true)).Returns(new List<IIndexer> { GivenIndexer(1) });

            await Subject.EpisodeSearch(_episode, false, false);

            _calls.Should().BeEquivalentTo(new[] { (1, false), (1, false) });
            factory.Verify(f => f.AutomaticSearchEnabled(true), Times.Once());
            factory.VerifyNoOtherCalls();
        }
    }
}
