using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Exceptions;
using NzbDrone.Core.Indexers.Newznab;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.IndexerTests.NewznabTests
{
    [TestFixture]
    public class NewznabCacheOnlyCapabilitiesFixture : CoreTest<NewznabCapabilitiesProvider>
    {
        private readonly NewznabSettings _settings = new NewznabSettings { BaseUrl = "http://indexer.local" };

        [Test]
        public void uncached_capabilities_should_stop_cache_only_search_without_http()
        {
            using (IndexerCacheOnlyContext.Enter())
            {
                Assert.Throws<IndexerCacheOnlyUnsupportedException>(() => Subject.GetCapabilities(_settings));
            }

            Mocker.GetMock<IHttpClient>().VerifyNoOtherCalls();
        }

        [Test]
        public void cache_only_search_should_reuse_capabilities_already_in_memory()
        {
            var caps = ReadAllText("Files/Indexers/Newznab/newznab_caps.xml");
            var client = Mocker.GetMock<IHttpClient>();
            client.Setup(c => c.Get(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(r => new HttpResponse(r, new HttpHeader(), caps));

            var saved = Subject.GetCapabilities(_settings);

            using (IndexerCacheOnlyContext.Enter())
            {
                using (IndexerCacheOnlyContext.Enter())
                {
                    Subject.GetCapabilities(_settings).Should().BeSameAs(saved);
                }

                IndexerCacheOnlyContext.IsActive.Should().BeTrue();
            }

            IndexerCacheOnlyContext.IsActive.Should().BeFalse();
            client.Verify(c => c.Get(It.IsAny<HttpRequest>()), Times.Once());
        }
    }
}
