using System;
using System.Reflection;
using System.Runtime.Serialization;

namespace PandaDocDotNetSDK
{

    /// <summary>How an incoming document status relates to the one already stored.</summary>
    public enum PandaDocStatusMove
    {

        /// <summary>The incoming status is empty or not a status this client ranks.</summary>
        Unknown,

        /// <summary>The incoming status is the stored status.</summary>
        Unchanged,

        /// <summary>The incoming status is further along the main line.</summary>
        Advanced,

        /// <summary>The incoming status is earlier on the main line than the stored status.</summary>
        Regressed,

        /// <summary>The document is in external review or scheduled. It can rejoin the main line.</summary>
        Side,

        /// <summary>The document reached error, voided, declined, or rejected.</summary>
        Stopped

    }

    /// <summary>
    /// Whether a stored row should take an incoming status.
    /// A newer <c>date_modified</c> wins, including a revert to draft.
    /// When either time is missing, or the times are equal, a later main-line status wins and an earlier one is kept.
    /// A side status does not replace a known status unless its modified time is newer.
    /// </summary>
    public readonly struct PandaDocStatusDecision
    {

        internal PandaDocStatusDecision(PandaDocStatusMove move, bool apply, string? status)
        {
            Move = move;
            Apply = apply;
            Status = status;
        }

        public PandaDocStatusMove Move { get; }

        /// <summary>True when the incoming status should replace the stored one.</summary>
        public bool Apply { get; }

        /// <summary>The incoming status with surrounding space removed. Null when that status was empty.</summary>
        public string? Status { get; }

    }

    /// <summary>The document lifecycle <see cref="PandaDocClient.WaitUntilDocumentAsync"/> already uses.</summary>
    public static class PandaDocDocumentProgress
    {

        private static readonly string[] MainLine =
        {
            "document.uploaded",
            "document.draft",
            "document.sent",
            "document.viewed",
            "document.waiting_approval",
            "document.approved",
            "document.waiting_pay",
            "document.paid",
            "document.completed"
        };

        public static string Wire(DocumentStatusEnum value)
        {
            var name = value.ToString();
            var field = typeof(DocumentStatusEnum).GetField(name);
            var member = field?.GetCustomAttribute<EnumMemberAttribute>();
            return string.IsNullOrEmpty(member?.Value) ? name : member.Value;
        }

        public static DocumentStatusEnum? Parse(string? status)
        {
            if (string.IsNullOrEmpty(status))
            {
                return null;
            }

            foreach (var value in Enum.GetValues<DocumentStatusEnum>())
            {
                if (string.Equals(Wire(value), status, StringComparison.Ordinal))
                {
                    return value;
                }
            }

            return null;
        }

        public static bool IsStopped(string? status)
        {
            return string.Equals(status, "document.error", StringComparison.Ordinal)
                || string.Equals(status, "document.voided", StringComparison.Ordinal)
                || string.Equals(status, "document.declined", StringComparison.Ordinal)
                || string.Equals(status, "document.rejected", StringComparison.Ordinal);
        }

        public static bool IsSide(string? status)
        {
            return string.Equals(status, "document.external_review", StringComparison.Ordinal)
                || string.Equals(status, "document.scheduled", StringComparison.Ordinal);
        }

        /// <summary>
        /// True when <paramref name="status"/> is <paramref name="target"/> or later on the main line.
        /// A side status and a stopped status are not later than a main-line target.
        /// </summary>
        public static bool Reached(string? status, DocumentStatusEnum target)
        {
            return Reached(status, Wire(target));
        }

        public static bool Reached(string? status, string? targetWire)
        {
            if (string.IsNullOrEmpty(status) || string.IsNullOrEmpty(targetWire))
            {
                return false;
            }

            if (string.Equals(status, targetWire, StringComparison.Ordinal))
            {
                return true;
            }

            var currentIndex = MainIndex(status);
            var targetIndex = MainIndex(targetWire);
            return currentIndex >= 0 && targetIndex >= 0 && currentIndex >= targetIndex;
        }

        public static PandaDocStatusDecision Decide(string? currentStatus, DateTimeOffset? currentModified, string? incomingStatus, DateTimeOffset? incomingModified)
        {
            currentStatus = BlankToNull(currentStatus);
            incomingStatus = BlankToNull(incomingStatus);
            if (incomingStatus == null)
            {
                return new PandaDocStatusDecision(PandaDocStatusMove.Unknown, false, null);
            }

            var move = Classify(currentStatus, incomingStatus);
            var comparable = incomingModified != null && currentModified != null;
            if (comparable && incomingModified!.Value < currentModified!.Value)
            {
                return new PandaDocStatusDecision(move, false, incomingStatus);
            }

            if (comparable && incomingModified!.Value > currentModified!.Value)
            {
                return new PandaDocStatusDecision(move, true, incomingStatus);
            }

            var apply = move switch
            {
                PandaDocStatusMove.Advanced => true,
                PandaDocStatusMove.Stopped => !IsStopped(currentStatus),
                PandaDocStatusMove.Side => string.IsNullOrEmpty(currentStatus),
                PandaDocStatusMove.Unknown => string.IsNullOrEmpty(currentStatus),
                _ => false
            };
            return new PandaDocStatusDecision(move, apply, incomingStatus);
        }

        private static PandaDocStatusMove Classify(string? current, string incoming)
        {
            if (string.Equals(current, incoming, StringComparison.Ordinal))
            {
                return PandaDocStatusMove.Unchanged;
            }

            if (IsSide(incoming))
            {
                return PandaDocStatusMove.Side;
            }

            if (IsStopped(incoming))
            {
                return PandaDocStatusMove.Stopped;
            }

            var incomingIndex = MainIndex(incoming);
            if (incomingIndex < 0)
            {
                return PandaDocStatusMove.Unknown;
            }

            if (string.IsNullOrEmpty(current) || IsSide(current) || (MainIndex(current) < 0 && !IsStopped(current)))
            {
                return PandaDocStatusMove.Advanced;
            }

            if (IsStopped(current))
            {
                return PandaDocStatusMove.Regressed;
            }

            var currentIndex = MainIndex(current);
            if (incomingIndex > currentIndex)
            {
                return PandaDocStatusMove.Advanced;
            }

            if (incomingIndex == currentIndex)
            {
                return PandaDocStatusMove.Unchanged;
            }

            return PandaDocStatusMove.Regressed;
        }

        private static string? BlankToNull(string? status)
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return null;
            }

            return status.Trim();
        }

        private static int MainIndex(string? status)
        {
            if (string.IsNullOrEmpty(status))
            {
                return -1;
            }

            for (var index = 0; index < MainLine.Length; index++)
            {
                if (string.Equals(MainLine[index], status, StringComparison.Ordinal))
                {
                    return index;
                }
            }

            return -1;
        }

    }

}
