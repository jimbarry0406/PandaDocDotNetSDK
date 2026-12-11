using System;

namespace PandaDocDotNetSDK
{

    internal static class PandaDocStatuses
    {

        internal static string Wire(DocumentStatusEnum value)
        {
            return PandaDocDocumentProgress.Wire(value);
        }

        internal static DocumentStatusEnum? Parse(string? status)
        {
            return PandaDocDocumentProgress.Parse(status);
        }

        internal static bool IsStopped(string? status)
        {
            return PandaDocDocumentProgress.IsStopped(status);
        }

    }

}
