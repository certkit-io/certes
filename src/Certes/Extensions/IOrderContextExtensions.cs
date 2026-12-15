using System;
using System.Threading.Tasks;
using Certes.Acme;
using Certes.Acme.Resource;
using Certes.Pkcs;
using Certes.Properties;

namespace Certes
{
    /// <summary>
    /// Extension methods for <see cref="IOrderContext"/>.
    /// </summary>
    public static class IOrderContextExtensions
    {
        /// <summary>
        /// Finalizes the certificate order.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="csr">The CSR.</param>
        /// <param name="key">The private key for the certificate.</param>
        /// <returns>
        /// The order finalized.
        /// </returns>
        public static async Task<Order> Finalize(this IOrderContext context, CsrInfo csr, IKey key)
        {
            var builder = await context.CreateCsr(key);

            foreach (var (name, value) in csr.Fields)
            {
                builder.AddName(name, value);
            }

            if (string.IsNullOrWhiteSpace(csr.CommonName))
            {
                builder.AddName("CN", builder.SubjectAlternativeNames[0]);
            }

            return await context.Finalize(builder.Generate());
        }

        /// <summary>
        /// Creates CSR from the order.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="key">The private key.</param>
        /// <returns>The CSR.</returns>
        public static async Task<CertificationRequestBuilder> CreateCsr(this IOrderContext context, IKey key)
        {
            var builder = new CertificationRequestBuilder(key);
            var order = await context.Resource();
            foreach (var identifier in order.Identifiers)
            {
                builder.SubjectAlternativeNames.Add(identifier.Value);
            }

            return builder;
        }

        /// <summary>
        /// Finalizes and download the certifcate for the order.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="csr">The CSR.</param>
        /// <param name="key">The private key for the certificate.</param>
        /// <param name="retryCount">Retries shared by order readiness, processing, certificate URI polling, and certificate downloads. (default = 1)</param>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <returns>
        /// The certificate generated.
        /// </returns>
        public static Task<CertificateChain> Generate(this IOrderContext context, CsrInfo csr, IKey key, string preferredChain = null, int retryCount = 1)
        {
            return GenerateCore(context, () => context.Finalize(csr, key), preferredChain, retryCount);
        }

        /// <summary>
        /// Finalizes the order with a caller-supplied CSR and downloads the certificate.
        /// Waits for the order to become ready before submitting the CSR.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="csr">The CSR in DER.</param>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <param name="retryCount">Retries shared by order readiness, processing, certificate URI polling, and certificate downloads. (default = 1)</param>
        /// <returns>The certificate generated.</returns>
        public static Task<CertificateChain> Generate(this IOrderContext context, byte[] csr, string preferredChain = null, int retryCount = 1)
        {
            return GenerateCore(context, () => context.Finalize(csr), preferredChain, retryCount);
        }

        /// <summary>
        /// Finalizes and downloads the certificate for the order, retrying until
        /// the order completes or <paramref name="maxWait"/> elapses.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="csr">The CSR.</param>
        /// <param name="key">The private key for the certificate.</param>
        /// <param name="maxWait">Maximum time to spend waiting for order readiness, finalization and download.</param>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <returns>The certificate generated.</returns>
        public static Task<CertificateChain> Generate(this IOrderContext context, CsrInfo csr, IKey key, TimeSpan maxWait, string preferredChain = null)
        {
            return GenerateCore(context, () => context.Finalize(csr, key), maxWait, preferredChain);
        }

        /// <summary>
        /// Finalizes the order with a caller-supplied CSR and downloads the certificate,
        /// retrying until the order completes or <paramref name="maxWait"/> elapses.
        /// Waits for the order to become ready before submitting the CSR.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="csr">The CSR in DER.</param>
        /// <param name="maxWait">Maximum time to spend waiting for order readiness, finalization and download.</param>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <returns>The certificate generated.</returns>
        public static Task<CertificateChain> Generate(this IOrderContext context, byte[] csr, TimeSpan maxWait, string preferredChain = null)
        {
            return GenerateCore(context, () => context.Finalize(csr), maxWait, preferredChain);
        }

        private static async Task<CertificateChain> GenerateCore(IOrderContext context, Func<Task<Order>> finalize, string preferredChain, int retryCount)
        {
            var order = await context.Resource();
            while (order?.Status == OrderStatus.Pending && retryCount-- > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(OrderContext.GetRetryDelaySeconds(context.RetryAfter)));
                order = await context.Resource();
            }

            if (order?.Status != OrderStatus.Ready)
            {
                throw new AcmeException(string.Format(Strings.ErrorInvalidOrderStatusForFinalize, order?.Status?.ToString() ?? "Unknown"));
            }

            order = await finalize();

            while (IsAwaitingFinalization(order) && retryCount-- > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(OrderContext.GetRetryDelaySeconds(context.RetryAfter)));
                order = await context.Resource();
            }

            if (order?.Status != OrderStatus.Valid)
            {
                throw new AcmeException(Strings.ErrorFinalizeFailed);
            }

            return await context.Download(preferredChain, retryCount);
        }

        private static async Task<CertificateChain> GenerateCore(IOrderContext context, Func<Task<Order>> finalize, TimeSpan maxWait, string preferredChain)
        {
            var deadline = DateTime.UtcNow + maxWait;

            var order = await context.Resource();
            while (order?.Status == OrderStatus.Pending && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(OrderContext.GetRetryDelaySeconds(context.RetryAfter)));
                order = await context.Resource();
            }

            if (order?.Status != OrderStatus.Ready)
            {
                throw new AcmeException(string.Format(Strings.ErrorInvalidOrderStatusForFinalize, order?.Status?.ToString() ?? "Unknown"));
            }

            order = await finalize();

            while (IsAwaitingFinalization(order) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(OrderContext.GetRetryDelaySeconds(context.RetryAfter)));
                order = await context.Resource();
            }

            if (order?.Status != OrderStatus.Valid)
            {
                throw new AcmeException(Strings.ErrorFinalizeFailed);
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;

            return await context.Download(remaining, preferredChain);
        }

        // Some CAs briefly report Pending after finalization; keep polling rather than failing.
        private static bool IsAwaitingFinalization(Order order)
        {
            return order == null ||
                order.Status == OrderStatus.Pending ||
                order.Status == OrderStatus.Processing;
        }

        /// <summary>
        /// Gets the authorization by identifier.
        /// </summary>
        /// <param name="context">The order context.</param>
        /// <param name="value">The identifier value.</param>
        /// <param name="type">The identifier type.</param>
        /// <returns>The authorization found.</returns>
        public static async Task<IAuthorizationContext> Authorization(this IOrderContext context, string value, IdentifierType type = IdentifierType.Dns)
        {
            var wildcard = value.StartsWith("*.");
            if (wildcard)
            {
                value = value.Substring(2);
            }

            foreach (var authzCtx in await context.Authorizations())
            {
                var authz = await authzCtx.Resource();
                if (string.Equals(authz.Identifier.Value, value, StringComparison.OrdinalIgnoreCase) &&
                    wildcard == authz.Wildcard.GetValueOrDefault() &&
                    authz.Identifier.Type == type)
                {
                    return authzCtx;
                }
            }

            return null;
        }
    }
}
