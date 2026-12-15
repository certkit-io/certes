using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Certes.Acme.Resource;

namespace Certes.Acme
{
    /// <summary>
    /// Presents the context for ACME order operations.
    /// </summary>
    public interface IOrderContext : IResourceContext<Order>
    {
        /// <summary>
        /// Gets the authorizations for this order.
        /// </summary>
        /// <returns>
        /// The list of authorizations.
        /// </returns>
        Task<IEnumerable<IAuthorizationContext>> Authorizations();

        /// <summary>
        /// Finalizes the certificate order.
        /// </summary>
        /// <param name="csr">The CSR in DER.</param>
        /// <returns>The order finalized.</returns>
        /// <remarks>
        /// Sends the CSR immediately without waiting for the order to become ready.
        /// Use the <c>Generate</c> extension overloads that take a DER CSR to wait for readiness first.
        /// </remarks>
        Task<Order> Finalize(byte[] csr);
        
        /// <summary>
        /// Downloads the certificate chain in PEM.
        /// </summary>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <param name="numRetries">The number of retries while waiting for the certificate URI or after a transient download failure.</param>
        /// <returns>The certificate chain in PEM.</returns>
        Task<CertificateChain> Download(string preferredChain = null, int numRetries = 1);

        /// <summary>
        /// Downloads the certificate chain in PEM, retrying until the certificate URI
        /// becomes available or <paramref name="maxWait"/> elapses.
        /// </summary>
        /// <param name="maxWait">Maximum time to spend waiting for the certificate URI or retrying transient download failures.</param>
        /// <param name="preferredChain">The preferred Root Certificate.</param>
        /// <returns>The certificate chain in PEM.</returns>
        Task<CertificateChain> Download(TimeSpan maxWait, string preferredChain = null);
    }
}
