using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Translations;
using NzbDrone.Core.Optimize;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.IndexerSearchTests
{
    [TestFixture]
    [NonParallelizable]
    public class CacheOnlyReleaseSearchFixture : CoreTest<ReleaseSearchService>
    {
        private readonly Movie _movie = new Movie { Title = "Movie", Tags = new HashSet<int> { 3 } };
        private OptimizeSettings _previousSettings;

        [SetUp]
        public void Setup()
        {
            _previousSettings = OptimizeSettings.Current;
            _movie.LastSearchTime = null;

            Mocker.GetMock<IMovieTranslationService>()
                .Setup(s => s.GetAllTranslationsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<MovieTranslation>());

            Mocker.GetMock<IMakeDownloadDecision>()
                .Setup(s => s.GetSearchDecision(It.IsAny<List<ReleaseInfo>>(), It.IsAny<SearchCriteriaBase>()))
                .Returns(new List<DownloadDecision>());
        }

        [TearDown]
        public void RestoreSettings()
        {
            OptimizeSettings.Current = _previousSettings;
        }

        private static void Configure(bool enabled, string header = "X-Search-Cache")
        {
            IndexerRateLimitOptions.Current = new IndexerRateLimitOptions(
                IndexerRateLimitOptions.StockRateLimit, header, "HIT", IndexerRateLimitOptions.GrabRateLimit, enabled);
        }

        private static Mock<IIndexer> Indexer(int id, params int[] tags)
        {
            var indexer = new Mock<IIndexer>();
            indexer.SetupGet(i => i.Definition).Returns(new IndexerDefinition { Id = id, Tags = new HashSet<int>(tags) });

            return indexer;
        }

        private static List<bool> ObserveContext(Mock<IIndexer> indexer, ReleaseInfo release)
        {
            var observations = new List<bool>();
            indexer.Setup(i => i.Fetch(It.IsAny<MovieSearchCriteria>()))
                .Returns(async () =>
                {
                    observations.Add(IndexerCacheOnlyContext.IsActive);
                    await Task.Yield();
                    observations.Add(IndexerCacheOnlyContext.IsActive);

                    return (IList<ReleaseInfo>)new[] { release };
                });

            return observations;
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task active_and_blocked_indexers_should_have_isolated_contexts_and_combine_results(bool interactive)
        {
            Configure(true);
            var active = Indexer(1);
            var blocked = Indexer(2, 3);
            var duplicateBlocked = Indexer(2, 3);
            var wrongTag = Indexer(3, 7);
            var blockedWrongTag = Indexer(4, 9);
            var activeRelease = new ReleaseInfo { Guid = "active" };
            var blockedRelease = new ReleaseInfo { Guid = "cache" };
            var activeContext = ObserveContext(active, activeRelease);
            var blockedContext = ObserveContext(blocked, blockedRelease);

            var factory = Mocker.GetMock<IIndexerFactory>();
            var activeIndexers = new List<IIndexer> { active.Object, wrongTag.Object };
            var allIndexers = new List<IIndexer> { active.Object, blocked.Object, duplicateBlocked.Object, wrongTag.Object, blockedWrongTag.Object };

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

            await Subject.MovieSearch(_movie, true, interactive);

            activeContext.Should().Equal(false, false);
            blockedContext.Should().Equal(true, true);
            IndexerCacheOnlyContext.IsActive.Should().BeFalse();
            duplicateBlocked.Verify(i => i.Fetch(It.IsAny<MovieSearchCriteria>()), Times.Never());
            wrongTag.Verify(i => i.Fetch(It.IsAny<MovieSearchCriteria>()), Times.Never());
            blockedWrongTag.Verify(i => i.Fetch(It.IsAny<MovieSearchCriteria>()), Times.Never());
            Mocker.GetMock<IMakeDownloadDecision>().Verify(d => d.GetSearchDecision(
                It.Is<List<ReleaseInfo>>(releases => releases.Count == 2 && releases.Contains(activeRelease) && releases.Contains(blockedRelease)),
                It.IsAny<SearchCriteriaBase>()), Times.Once());
            Mocker.GetMock<IMovieService>().Verify(s => s.UpdateLastSearchTime(_movie), Times.Once());
            _movie.LastSearchTime.Should().NotBeNull();
        }

        [Test]
        public async Task a_cache_only_search_should_leave_last_search_time_unchanged()
        {
            Configure(true);
            var previousTime = DateTime.UtcNow.AddDays(-1);
            _movie.LastSearchTime = previousTime;
            var blocked = Indexer(1);
            var observations = ObserveContext(blocked, new ReleaseInfo());
            var factory = Mocker.GetMock<IIndexerFactory>();
            factory.Setup(f => f.AutomaticSearchEnabled(true)).Returns(new List<IIndexer>());
            factory.Setup(f => f.AutomaticSearchEnabled(false)).Returns(new List<IIndexer> { blocked.Object });

            await Subject.MovieSearch(_movie, true, false);

            observations.Should().Equal(true, true);
            _movie.LastSearchTime.Should().Be(previousTime);
            Mocker.GetMock<IMovieService>().Verify(s => s.UpdateLastSearchTime(_movie), Times.Never());
        }

        [TestCase(false, "X-Search-Cache")]
        [TestCase(true, null)]
        public async Task stock_dispatch_should_only_query_active_indexers(bool enabled, string header)
        {
            Configure(enabled, header);
            var active = Indexer(1);
            var observations = ObserveContext(active, new ReleaseInfo());
            var factory = Mocker.GetMock<IIndexerFactory>();
            factory.Setup(f => f.AutomaticSearchEnabled(true)).Returns(new List<IIndexer> { active.Object });

            await Subject.MovieSearch(_movie, false, false);

            observations.Should().Equal(false, false);
            factory.Verify(f => f.AutomaticSearchEnabled(false), Times.Never());
            Mocker.GetMock<IMovieService>().Verify(s => s.UpdateLastSearchTime(_movie), Times.Once());
        }
    }
}
