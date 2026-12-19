using System;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Keeps the process-wide rate gate (keyed per quota owner) and the create and send hold maps (keyed per credential) alive while a client uses them.
    /// Without a lease those entries are dropped once idle, which keeps a long-running process from holding one entry per credential forever.
    /// </summary>
    internal static class PandaDocSharedLease
    {

        public const string CreateScope = "create";

        public const string SendScope = "send";

        /// <summary>Retains the gate and hold maps for the credential stamped on <paramref name="probe"/>. Dispose once, when the client is disposed.</summary>
        public static IDisposable Acquire(HttpRequestMessage probe)
        {
            if (probe == null)
            {
                throw new ArgumentNullException(nameof(probe));
            }

            // The gate is per quota owner; the hold maps are per credential, so two workspaces with one quota owner never share holds.
            var credential = PandaDocRateGate.Tenant(probe);
            var gate = PandaDocRateGate.RetainShared(probe);
            var create = PandaDocHoldMap.Retain(CreateScope, credential);
            var send = PandaDocHoldMap.Retain(SendScope, credential);
            return new PandaDocLease(() =>
            {
                send.Dispose();
                create.Dispose();
                gate.Dispose();
            });
        }

    }

}
