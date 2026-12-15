using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Certes.Acme.Resource;
using Certes.Jws;
using Moq;
using Xunit;

namespace Certes.Acme
{
    public class OrderContextTests
    {
        private readonly Uri location = new Uri("http://acme.d/order/101");
        private readonly Uri certUri = new Uri("http://acme.d/cert/101");
        private readonly Mock<IAcmeContext> contextMock = new Mock<IAcmeContext>(MockBehavior.Strict);
        private readonly Mock<IAcmeHttpClient> httpClientMock = new Mock<IAcmeHttpClient>(MockBehavior.Strict);

        [Fact]
        public async Task CanLoadAuthorizations()
        {
            var order = new Order
            {
                Authorizations = new[]
                {
                    new Uri("http://acme.d/acct/1/authz/1"),
                    new Uri("http://acme.d/acct/1/authz/2"),
                }
            };

            var expectedPayload = new JwsSigner(Helper.GetKeyV2())
                .Sign("", null, location, "nonce");

            contextMock.Reset();
            httpClientMock.Reset();

            contextMock
                .Setup(c => c.GetDirectory())
                .ReturnsAsync(Helper.MockDirectoryV2);
            contextMock
                .SetupGet(c => c.AccountKey)
                .Returns(Helper.GetKeyV2());
            contextMock
                .SetupGet(c => c.BadNonceRetryCount)
                .Returns(1);
            contextMock.SetupGet(c => c.HttpClient).Returns(httpClientMock.Object);
            contextMock
                .Setup(c => c.Sign(It.IsAny<object>(), It.IsAny<Uri>()))
                .Callback((object payload, Uri loc) =>
                {
                    Assert.Null(payload);
                    Assert.Equal(location, loc);
                })
                .ReturnsAsync(expectedPayload);
            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .Callback((Uri _, object o) =>
                {
                    var p = (JwsPayload)o;
                    Assert.Equal(expectedPayload.Payload, p.Payload);
                    Assert.Equal(expectedPayload.Protected, p.Protected);
                })
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, order, default, default));

            var ctx = new OrderContext(contextMock.Object, location);
            var authzs = await ctx.Authorizations();
            Assert.Equal(order.Authorizations, authzs.Select(a => a.Location));

            // check the context returns empty list instead of null
            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order(), default, default));
            authzs = await ctx.Authorizations();
            Assert.Empty(authzs);
        }

        [Theory]
        [InlineData(-1, 1)]
        [InlineData(0, 1)]
        [InlineData(5, 5)]
        [InlineData(15, 10)]
        public void RetryDelayIsClamped(int retryAfter, int expectedDelay)
        {
            Assert.Equal(expectedDelay, OrderContext.GetRetryDelaySeconds(retryAfter));
        }

        [Fact]
        public async Task ResourceUpdatesRetryAfter()
        {
            SetupCommonContext();
            var order = new Order();

            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, order, default, default, retryAfter: 7));

            var ctx = new OrderContext(contextMock.Object, location);
            var actual = await ctx.Resource();

            Assert.Same(order, actual);
            Assert.Equal(7, ctx.RetryAfter);
        }

        [Fact]
        public async Task FinalizeUpdatesRetryAfter()
        {
            SetupCommonContext();
            var finalizeUri = new Uri("http://acme.d/order/101/finalize");
            var order = new Order { Finalize = finalizeUri };
            var finalized = new Order { Status = OrderStatus.Processing };

            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, order, default, default, retryAfter: 3));
            httpClientMock
                .Setup(m => m.Post<Order>(finalizeUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, finalized, default, default, retryAfter: 11));

            var ctx = new OrderContext(contextMock.Object, location);
            var actual = await ctx.Finalize(new byte[] { 1, 2, 3 });

            Assert.Same(finalized, actual);
            Assert.Equal(11, ctx.RetryAfter);
        }

        [Fact]
        public async Task DownloadRetriesOrderUntilCertificateUriIsAvailable()
        {
            SetupCommonContext();

            var pem = File.ReadAllText("./Data/leaf-cert.pem").Trim();
            var ctx = new TestOrderContext(contextMock.Object, location);

            httpClientMock
                .SetupSequence(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order(), default, default, retryAfter: 0))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order { Certificate = certUri }, default, default, retryAfter: 0));
            httpClientMock
                .Setup(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, pem, default, default));

            var cert = await ctx.Download(numRetries: 1);

            Assert.NotNull(cert.Certificate);
            Assert.Empty(cert.Issuers);
            Assert.Single(ctx.DelayArguments);
            Assert.Equal(0, ctx.DelayArguments[0]);
            httpClientMock.Verify(m => m.Post<Order>(location, It.IsAny<JwsPayload>()), Times.Exactly(2));
            httpClientMock.Verify(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()), Times.Once);
        }

        [Fact]
        public async Task DownloadFailsWhenCertificateUriIsStillMissingAfterRetries()
        {
            SetupCommonContext();

            var ctx = new TestOrderContext(contextMock.Object, location);

            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order(), default, default, retryAfter: 12));

            var ex = await Assert.ThrowsAsync<AcmeException>(() => ctx.Download(numRetries: 0));

            Assert.Contains(location.ToString(), ex.Message);
            Assert.Empty(ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<Order>(location, It.IsAny<JwsPayload>()), Times.Once);
        }

        [Theory]
        [InlineData(0, "urn:ietf:params:acme:error:serverInternal")]
        [InlineData(500, null)]
        [InlineData(502, null)]
        [InlineData(503, null)]
        [InlineData(504, null)]
        public async Task DownloadRetriesOnlyTheCertificateRequest(int status, string type)
        {
            var ctx = SetupDownload();
            var error = new AcmeError { Status = (HttpStatusCode)status, Type = type };
            var pem = File.ReadAllText("./Data/leaf-cert.pem").Trim();
            httpClientMock
                .SetupSequence(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, null, null, error, retryAfter: 4))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, pem, null, null));

            var chain = await ctx.Download(TimeSpan.FromMinutes(1));

            Assert.Equal(pem, chain.Certificate.ToPem());
            Assert.Equal(new[] { 4 }, ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<Order>(location, It.IsAny<JwsPayload>()), Times.Once);
            contextMock.Verify(m => m.Sign(null, certUri), Times.Exactly(2));
        }

        [Theory]
        [InlineData(429, "rateLimited")]
        [InlineData(503, "rateLimited")]
        [InlineData(403, "unauthorized")]
        [InlineData(400, "malformed")]
        [InlineData(400, "badCSR")]
        public async Task DownloadSurfacesPermanentErrorsImmediately(int status, string type)
        {
            var ctx = SetupDownload();
            var error = new AcmeError
            {
                Status = (HttpStatusCode)status,
                Type = "urn:ietf:params:acme:error:" + type,
                Detail = "Certificate download rejected",
            };
            httpClientMock
                .Setup(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, null, null, error, retryAfter: 2));

            var ex = await Assert.ThrowsAsync<AcmeRequestException>(() => ctx.Download(numRetries: 3));

            Assert.Same(error, ex.Error);
            Assert.Contains(error.Detail, ex.Message);
            Assert.Contains(certUri.ToString(), ex.Message);
            Assert.Empty(ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()), Times.Once);
        }

        [Fact]
        public async Task DownloadSharesRetriesBetweenOrderAndCertificate()
        {
            SetupCommonContext();
            var ctx = new TestOrderContext(contextMock.Object, location);
            var firstError = new AcmeError { Status = HttpStatusCode.ServiceUnavailable };
            var lastError = new AcmeError { Status = HttpStatusCode.GatewayTimeout };
            httpClientMock
                .SetupSequence(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order(), null, null, retryAfter: 2))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, new Order { Certificate = certUri }, null, null));
            httpClientMock
                .SetupSequence(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, null, null, firstError, retryAfter: 3))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, null, null, lastError));

            var ex = await Assert.ThrowsAsync<AcmeRequestException>(() => ctx.Download(numRetries: 2));

            Assert.Same(lastError, ex.Error);
            Assert.Equal(new[] { 2, 3 }, ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()), Times.Exactly(2));
        }

        [Fact]
        public async Task DownloadReportsEmptyCertificateAfterRetries()
        {
            var ctx = SetupDownload();
            httpClientMock
                .SetupSequence(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, null, null, null))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, " \r\n", null, null));

            var ex = await Assert.ThrowsAsync<AcmeException>(() => ctx.Download(numRetries: 1));

            Assert.Contains(certUri.ToString(), ex.Message);
            Assert.Equal(new[] { 0 }, ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()), Times.Exactly(2));
        }

        [Fact]
        public async Task DownloadRetriesEmptyAlternateWithoutRefetchingDefaultChain()
        {
            var ctx = SetupDownload();
            var alternate = new Uri("http://acme.d/cert/101/alternate");
            var links = new[] { alternate }.ToLookup(_ => "alternate");
            var defaultPem = File.ReadAllText("./Data/defaultLeaf.pem");
            var alternatePem = File.ReadAllText("./Data/alternateLeaf.pem").Trim();
            httpClientMock
                .Setup(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(certUri, defaultPem, links, null));
            httpClientMock
                .SetupSequence(m => m.Post<string>(alternate, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<string>(alternate, "", null, null, retryAfter: 3))
                .ReturnsAsync(new AcmeHttpResponse<string>(alternate, alternatePem, null, null));

            var chain = await ctx.Download("AlternateRoot", numRetries: 1);

            Assert.Equal(alternatePem, chain.Certificate.ToPem());
            Assert.Equal(new[] { 3 }, ctx.DelayArguments);
            httpClientMock.Verify(m => m.Post<string>(certUri, It.IsAny<JwsPayload>()), Times.Once);
        }

        private TestOrderContext SetupDownload()
        {
            SetupCommonContext();
            var order = new Order { Certificate = certUri, Status = OrderStatus.Valid };
            httpClientMock
                .Setup(m => m.Post<Order>(location, It.IsAny<JwsPayload>()))
                .ReturnsAsync(new AcmeHttpResponse<Order>(location, order, null, null));
            return new TestOrderContext(contextMock.Object, location);
        }

        private void SetupCommonContext()
        {
            contextMock.Reset();
            httpClientMock.Reset();

            contextMock
                .SetupGet(c => c.BadNonceRetryCount)
                .Returns(1);
            contextMock
                .SetupGet(c => c.HttpClient)
                .Returns(httpClientMock.Object);
            contextMock
                .Setup(c => c.Sign(It.IsAny<object>(), It.IsAny<Uri>()))
                .ReturnsAsync(new JwsPayload
                {
                    Payload = "payload",
                    Protected = "protected",
                    Signature = "signature"
                });
        }

        private sealed class TestOrderContext : OrderContext
        {
            public TestOrderContext(IAcmeContext context, Uri location)
                : base(context, location)
            {
            }

            public IList<int> DelayArguments { get; } = new List<int>();

            protected override Task DelayBeforeRetry(int retryAfterSeconds)
            {
                DelayArguments.Add(retryAfterSeconds);
                return Task.CompletedTask;
            }
        }
    }
}
