using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Certes.Acme.Resource;
using Certes.Jws;
using Certes.Properties;

namespace Certes.Acme
{
    /// <summary>
    /// Represents the context for ACME order operations.
    /// </summary>
    /// <seealso cref="Certes.Acme.IOrderContext" />
    internal class OrderContext : EntityContext<Order>, IOrderContext
    {
        public OrderContext(
            IAcmeContext context,
            Uri location)
            : base(context, location)
        {
        }

        /// <summary>
        /// Gets the authorizations for this order.
        /// </summary>
        /// <returns>
        /// The list of authorizations.
        /// </returns>
        public async Task<IEnumerable<IAuthorizationContext>> Authorizations()
        {
            var order = await Resource();
            return order
                .Authorizations?
                .Select(a => new AuthorizationContext(Context, a)) ??
                Enumerable.Empty<IAuthorizationContext>();
        }

        /// <summary>
        /// Finalizes the certificate order.
        /// </summary>
        /// <param name="csr">The CSR in DER.</param>
        /// <returns>
        /// The order finalized.
        /// </returns>
        public async Task<Order> Finalize(byte[] csr)
        {
            var order = await Resource();
            var payload = new Order.Payload { Csr = JwsConvert.ToBase64String(csr) };
            var resp = await Context.HttpClient.Post<Order>(Context, order.Finalize, payload, true);
            RetryAfter = resp.RetryAfter;
            return resp.Resource;
        }

        /// <summary>
        /// Downloads the certificate chain in PEM.
        /// <param name="preferredChain">The preferred Root Certificate</param>
        /// <param name="numRetries">The number of retries while waiting for the certificate URI to become available.</param>
        /// </summary>
        /// <returns>The certificate chain in PEM.</returns>
        public Task<CertificateChain> Download(string preferredChain = null, int numRetries = 1)
        {
            return DownloadCore(preferredChain, () => numRetries-- > 0);
        }

        /// <inheritdoc/>
        public Task<CertificateChain> Download(TimeSpan maxWait, string preferredChain = null)
        {
            var deadline = DateTime.UtcNow + maxWait;
            return DownloadCore(preferredChain, () => DateTime.UtcNow < deadline);
        }

        private async Task<CertificateChain> DownloadCore(string preferredChain, Func<bool> canRetry)
        {
            var order = await Resource();
            while (order?.Certificate == null && canRetry())
            {
                await DelayBeforeRetry(RetryAfter);
                order = await Resource();
            }

            if (order?.Certificate == null)
            {
                throw new AcmeException($"Certificate URI is not available for order '{Location}'.");
            }

            var resp = await PostCertificate(order.Certificate, canRetry);

            var defaultChain = new CertificateChain(resp.Resource);
            if (defaultChain.MatchesPreferredChain(preferredChain) || resp.Links == null || !resp.Links.Contains("alternate"))
                return defaultChain;

            var alternateLinks = resp.Links["alternate"].ToList();
            foreach (var alternate in alternateLinks)
            {
                resp = await PostCertificate(alternate, canRetry);
                var chain = new CertificateChain(resp.Resource);

                if (chain.MatchesPreferredChain(preferredChain))
                    return chain;
            }

            return defaultChain;
        }

        private async Task<AcmeHttpResponse<string>> PostCertificate(Uri uri, Func<bool> canRetry)
        {
            while (true)
            {
                var resp = await Context.HttpClient.Post<string>(Context, uri, null, false);
                if (resp.Error == null && !string.IsNullOrWhiteSpace(resp.Resource))
                    return resp;

                if (!IsTransient(resp.Error) || !canRetry())
                {
                    if (resp.Error != null)
                        throw new AcmeRequestException(string.Format(Strings.ErrorFetchResource, uri), resp.Error);

                    throw new AcmeException($"Empty certificate response from '{uri}'.");
                }

                await DelayBeforeRetry(resp.RetryAfter);
            }
        }

        // An empty response (error == null) or a server-side failure other than a rate limit.
        private static bool IsTransient(AcmeError error)
        {
            if (error == null)
                return true;

            if (error.Type == "urn:ietf:params:acme:error:rateLimited")
                return false;

            return error.Type == "urn:ietf:params:acme:error:serverInternal" ||
                error.Status is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
        }

        protected virtual Task DelayBeforeRetry(int retryAfterSeconds)
        {
            return Task.Delay(TimeSpan.FromSeconds(GetRetryDelaySeconds(retryAfterSeconds)));
        }

        internal static int GetRetryDelaySeconds(int retryAfter)
        {
            return Math.Min(Math.Max(retryAfter, 1), 10);
        }
    }
}
