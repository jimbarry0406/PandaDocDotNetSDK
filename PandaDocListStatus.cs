using System;

namespace PandaDocDotNetSDK
{

    /// <summary>Maps a document status onto the numeric code the list endpoint expects.</summary>
    public static class PandaDocListStatus
    {

        public static DocumentStatusRequestEnum For(DocumentStatusEnum status)
        {
            return status switch
            {
                DocumentStatusEnum.DocumentDraft => DocumentStatusRequestEnum._0,
                DocumentStatusEnum.DocumentSent => DocumentStatusRequestEnum._1,
                DocumentStatusEnum.DocumentCompleted => DocumentStatusRequestEnum._2,
                DocumentStatusEnum.DocumentUploaded => DocumentStatusRequestEnum._3,
                DocumentStatusEnum.DocumentError => DocumentStatusRequestEnum._4,
                DocumentStatusEnum.DocumentViewed => DocumentStatusRequestEnum._5,
                DocumentStatusEnum.DocumentWaitingApproval => DocumentStatusRequestEnum._6,
                DocumentStatusEnum.DocumentApproved => DocumentStatusRequestEnum._7,
                DocumentStatusEnum.DocumentRejected => DocumentStatusRequestEnum._8,
                DocumentStatusEnum.DocumentWaitingPay => DocumentStatusRequestEnum._9,
                DocumentStatusEnum.DocumentPaid => DocumentStatusRequestEnum._10,
                DocumentStatusEnum.DocumentVoided => DocumentStatusRequestEnum._11,
                DocumentStatusEnum.DocumentDeclined => DocumentStatusRequestEnum._12,
                DocumentStatusEnum.DocumentExternalReview => DocumentStatusRequestEnum._13,
                DocumentStatusEnum.DocumentScheduled => DocumentStatusRequestEnum._14,
                _ => throw new ArgumentOutOfRangeException(nameof(status), status, "There is no list filter for this status.")
            };
        }

    }

}
