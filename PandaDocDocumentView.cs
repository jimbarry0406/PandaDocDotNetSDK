using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PandaDocDotNetSDK
{

    /// <summary>One filled or empty document field, reduced to text a report can store.</summary>
    public readonly struct PandaDocFieldAnswer
    {

        public PandaDocFieldAnswer(string name, string? type, string? value)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A field name is required.", nameof(name));
            }

            Name = name.Trim();
            Type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
            Value = value;
        }

        public string Name { get; }

        public string? Type { get; }

        public string? Value { get; }

    }

    /// <summary>One signer or group member, with the fields a tracker stores.</summary>
    public sealed class PandaDocRecipientView
    {

        internal PandaDocRecipientView(string? email, string? phone, string? firstName, string? lastName, bool hasCompleted, DateTimeOffset? signedAt, int? signingOrder, IReadOnlyList<string> roles)
        {
            Email = email;
            Phone = phone;
            FirstName = firstName;
            LastName = lastName;
            HasCompleted = hasCompleted;
            SignedAt = signedAt;
            SigningOrder = signingOrder;
            Roles = roles;
        }

        public string? Email { get; }

        public string? Phone { get; }

        public string? FirstName { get; }

        public string? LastName { get; }

        public bool HasCompleted { get; }

        public DateTimeOffset? SignedAt { get; }

        public int? SigningOrder { get; }

        public IReadOnlyList<string> Roles { get; }

    }

    /// <summary>
    /// The document fields a list, a status read, a details read, and a webhook can share.
    /// A list row has no recipients, metadata, or total. Those stay empty rather than being invented.
    /// </summary>
    public sealed class PandaDocDocumentView
    {

        private static readonly IReadOnlyDictionary<string, string> EmptyMetadata = new Dictionary<string, string>();

        private static readonly IReadOnlyList<PandaDocRecipientView> EmptyRecipients = Array.Empty<PandaDocRecipientView>();

        private static readonly IReadOnlyList<string> EmptyTags = Array.Empty<string>();

        private static readonly IReadOnlyList<PandaDocFieldAnswer> EmptyFields = Array.Empty<PandaDocFieldAnswer>();

        private PandaDocDocumentView()
        {
            Metadata = EmptyMetadata;
            Recipients = EmptyRecipients;
            Tags = EmptyTags;
            Fields = EmptyFields;
        }

        /// <summary>
        /// Recipients who have not completed, in signing order.
        /// A missing order sorts after a numbered one. The original order breaks ties.
        /// </summary>
        public IReadOnlyList<PandaDocRecipientView> OutstandingRecipients
        {
            get
            {
                if (Recipients.Count == 0)
                {
                    return EmptyRecipients;
                }

                var pending = new List<(PandaDocRecipientView Recipient, int Index)>();
                for (var index = 0; index < Recipients.Count; index++)
                {
                    if (!Recipients[index].HasCompleted)
                    {
                        pending.Add((Recipients[index], index));
                    }
                }

                if (pending.Count == 0)
                {
                    return EmptyRecipients;
                }

                pending.Sort(static (left, right) =>
                {
                    var leftOrder = left.Recipient.SigningOrder;
                    var rightOrder = right.Recipient.SigningOrder;
                    if (leftOrder == null || rightOrder == null)
                    {
                        if (leftOrder == null && rightOrder == null)
                        {
                            return left.Index.CompareTo(right.Index);
                        }

                        return leftOrder == null ? 1 : -1;
                    }

                    var order = leftOrder.Value.CompareTo(rightOrder.Value);
                    return order != 0 ? order : left.Index.CompareTo(right.Index);
                });
                var result = new PandaDocRecipientView[pending.Count];
                for (var index = 0; index < pending.Count; index++)
                {
                    result[index] = pending[index].Recipient;
                }

                return result;
            }
        }

        public string? Id { get; private set; }

        public string? Name { get; private set; }

        public string? Status { get; private set; }

        public DocumentStatusEnum? StatusValue { get; private set; }

        public DateTimeOffset? CreatedAt { get; private set; }

        public DateTimeOffset? ModifiedAt { get; private set; }

        public DateTimeOffset? SentAt { get; private set; }

        public DateTimeOffset? CompletedAt { get; private set; }

        public DateTimeOffset? ExpirationAt { get; private set; }

        public string? TemplateId { get; private set; }

        public string? TemplateName { get; private set; }

        public string? GrandTotal { get; private set; }

        public string? Currency { get; private set; }

        /// <summary>
        /// <see cref="GrandTotal"/> parsed with the invariant culture.
        /// An unparseable total stays null.
        /// </summary>
        public decimal? Amount { get; private set; }

        /// <summary>Scalar field answers. A list row has none. Pricing-table rows stay on the details response.</summary>
        public IReadOnlyList<PandaDocFieldAnswer> Fields { get; private set; }

        public IReadOnlyDictionary<string, string> Metadata { get; private set; }

        public IReadOnlyList<PandaDocRecipientView> Recipients { get; private set; }

        public IReadOnlyList<string> Tags { get; private set; }

        public static PandaDocDocumentView From(DocumentListItem item)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            var view = new PandaDocDocumentView
            {
                Id = item.Id,
                Name = item.Name
            };
            view.SetStatus(item.Status);
            view.CreatedAt = ParseTime(item.DateCreated);
            view.SetModified(item.DateModified);
            view.SentAt = ParseTime(item.DateSent);
            view.CompletedAt = ParseTime(item.DateCompleted);
            view.ExpirationAt = ParseTime(item.ExpirationDate);
            view.ApplyMoney();
            return view;
        }

        public static PandaDocDocumentView From(DocumentStatusResponse status)
        {
            if (status == null)
            {
                throw new ArgumentNullException(nameof(status));
            }

            var view = new PandaDocDocumentView
            {
                Id = status.Id,
                Name = status.Name
            };
            view.SetStatus(status.Status);
            view.CreatedAt = ParseTime(status.DateCreated);
            view.SetModified(status.DateModified);
            view.CompletedAt = ParseTime(status.DateCompleted);
            view.ExpirationAt = ParseTime(status.ExpirationDate);
            view.ApplyMoney();
            return view;
        }

        public static PandaDocDocumentView From(DocumentDetailsResponse details)
        {
            if (details == null)
            {
                throw new ArgumentNullException(nameof(details));
            }

            var view = new PandaDocDocumentView
            {
                Id = details.Id,
                Name = details.Name,
                TemplateId = details.Template?.Id,
                TemplateName = details.Template?.Name,
                GrandTotal = details.GrandTotal?.Amount ?? details.Pricing?.Total,
                Currency = details.GrandTotal?.Currency
            };
            view.SetStatus(details.Status == null ? null : PandaDocDocumentProgress.Wire(details.Status.Value));
            view.CreatedAt = ParseTime(details.DateCreated);
            view.SetModified(details.DateModified);
            view.SentAt = ParseTime(details.DateSent);
            view.CompletedAt = ParseTime(details.DateCompleted);
            view.ExpirationAt = ParseTime(details.ExpirationDate);
            view.Metadata = CopyMetadata(details.Metadata);
            view.Tags = CopyTags(details.Tags);
            view.Recipients = CopyActors(details.Recipients);
            view.Fields = CopyFields(details.Fields);
            view.ApplyMoney();
            return view;
        }

        internal static PandaDocDocumentView FromData(JObject? data)
        {
            var view = new PandaDocDocumentView();
            if (data == null)
            {
                return view;
            }

            view.Id = Text(data["id"]);
            view.Name = Text(data["name"]);
            view.SetStatus(Text(data["status"]));
            view.CreatedAt = ParseTime(Text(data["date_created"]));
            view.SetModified(Text(data["date_modified"]));
            view.SentAt = ParseTime(Text(data["date_sent"]));
            view.CompletedAt = ParseTime(Text(data["date_completed"]));
            view.ExpirationAt = ParseTime(Text(data["expiration_date"]));
            view.TemplateId = Text(data["template_uuid"]) ?? Text(data["template"]?["id"]) ?? Text(data["template"]?["uuid"]);
            view.TemplateName = Text(data["template"]?["name"]);
            view.GrandTotal = Text(data["pricing"]?["total"]) ?? MoneyText(data["grand_total"]);
            view.Currency = data["grand_total"] is JObject total ? Text(total["currency"]) : null;
            view.Metadata = CopyMetadata(data["metadata"] as JObject);
            view.Tags = CopyTags(data["tags"] as JArray);
            view.Recipients = CopyRecipients(data["recipients"] as JArray);
            view.Fields = CopyFieldTokens(data["fields"]);
            view.ApplyMoney();
            return view;
        }

        private void SetStatus(string? status)
        {
            status = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
            Status = status;
            StatusValue = PandaDocDocumentProgress.Parse(Status);
        }

        private static DateTimeOffset? ParseTime(string? text)
        {
            return PandaDocTime.TryParse(text, out var value) ? value : null;
        }

        private static IReadOnlyDictionary<string, string> CopyMetadata(IDictionary<string, object>? source)
        {
            if (source == null || source.Count == 0)
            {
                return EmptyMetadata;
            }

            var copy = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
            foreach (var pair in source)
            {
                if (string.IsNullOrEmpty(pair.Key) || !TryScalar(pair.Value, out var text))
                {
                    continue;
                }

                copy[pair.Key] = text;
            }

            return copy.Count == 0 ? EmptyMetadata : copy;
        }

        private static IReadOnlyDictionary<string, string> CopyMetadata(JObject? source)
        {
            if (source == null || !source.HasValues)
            {
                return EmptyMetadata;
            }

            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in source.Properties())
            {
                if (string.IsNullOrEmpty(property.Name) || !TryScalar(property.Value, out var text))
                {
                    continue;
                }

                copy[property.Name] = text;
            }

            return copy.Count == 0 ? EmptyMetadata : copy;
        }

        private static bool TryScalar(object? value, out string text)
        {
            text = "";
            if (value == null || value is JToken { Type: JTokenType.Null })
            {
                return false;
            }

            if (value is JValue jValue)
            {
                return TryScalar(jValue.Value, out text);
            }

            if (value is JObject || value is JArray)
            {
                return false;
            }

            switch (value)
            {
                case string scalar:
                    text = scalar;
                    return true;
                case bool flag:
                    text = flag ? "true" : "false";
                    return true;
                case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                    text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                    return true;
                case DateTimeOffset stamp:
                    text = stamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    return true;
                case DateTime date:
                    text = new DateTimeOffset(DateTime.SpecifyKind(date, date.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : date.Kind)).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    return true;
                default:
                    return false;
            }
        }

        private static IReadOnlyList<string> CopyTags(IEnumerable<string>? tags)
        {
            if (tags == null)
            {
                return EmptyTags;
            }

            var copy = new List<string>();
            foreach (var tag in tags)
            {
                if (!string.IsNullOrEmpty(tag))
                {
                    copy.Add(tag);
                }
            }

            return copy.Count == 0 ? EmptyTags : copy;
        }

        private static IReadOnlyList<string> CopyTags(JArray? tags)
        {
            if (tags == null)
            {
                return EmptyTags;
            }

            var copy = new List<string>();
            foreach (var tag in tags)
            {
                var text = Text(tag);
                if (!string.IsNullOrEmpty(text))
                {
                    copy.Add(text);
                }
            }

            return copy.Count == 0 ? EmptyTags : copy;
        }

        private static IReadOnlyList<PandaDocRecipientView> CopyActors(IEnumerable<DocumentDetailsActor>? actors)
        {
            if (actors == null)
            {
                return EmptyRecipients;
            }

            var copy = new List<PandaDocRecipientView>();
            foreach (var actor in actors)
            {
                if (actor == null)
                {
                    continue;
                }

#pragma warning disable CS0612, CS0618
                var roles = RolesOf(actor.Roles, actor.Role);
#pragma warning restore CS0612, CS0618
                if (actor.Members != null && actor.Members.Count > 0)
                {
                    foreach (var member in actor.Members)
                    {
                        if (member == null)
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(member.Email) && string.IsNullOrWhiteSpace(member.FirstName) && string.IsNullOrWhiteSpace(member.LastName))
                        {
                            continue;
                        }

                        var signed = ParseTime(member.DateCurrentRevisionSigned);
                        copy.Add(new PandaDocRecipientView(member.Email, null, member.FirstName, member.LastName, signed != null, signed, actor.SigningOrder, roles));
                    }

                    continue;
                }

                if (string.IsNullOrWhiteSpace(actor.Email) && string.IsNullOrWhiteSpace(actor.Phone) && string.IsNullOrWhiteSpace(actor.FirstName) && string.IsNullOrWhiteSpace(actor.LastName))
                {
                    continue;
                }

                copy.Add(new PandaDocRecipientView(actor.Email, actor.Phone, actor.FirstName, actor.LastName, actor.HasCompleted == true, ParseTime(actor.DateCurrentRevisionSigned), actor.SigningOrder, roles));
            }

            return copy.Count == 0 ? EmptyRecipients : copy;
        }

        private static IReadOnlyList<PandaDocRecipientView> CopyRecipients(JArray? recipients)
        {
            if (recipients == null)
            {
                return EmptyRecipients;
            }

            var copy = new List<PandaDocRecipientView>();
            foreach (var token in recipients)
            {
                if (token is not JObject actor)
                {
                    continue;
                }

                var roles = RolesOf(actor["roles"] as JArray, Text(actor["role"]));
                var order = WholeNumber(actor["signing_order"]);
                if (actor["members"] is JArray members && members.Count > 0)
                {
                    foreach (var memberToken in members)
                    {
                        if (memberToken is not JObject member)
                        {
                            continue;
                        }

                        var memberEmail = Text(member["email"]);
                        var memberPhone = Text(member["phone"]);
                        var memberFirst = Text(member["first_name"]);
                        var memberLast = Text(member["last_name"]);
                        if (string.IsNullOrWhiteSpace(memberEmail) && string.IsNullOrWhiteSpace(memberPhone) && string.IsNullOrWhiteSpace(memberFirst) && string.IsNullOrWhiteSpace(memberLast))
                        {
                            continue;
                        }

                        var signed = ParseTime(Text(member["date_current_revision_signed"]));
                        copy.Add(new PandaDocRecipientView(memberEmail, memberPhone, memberFirst, memberLast, signed != null, signed, order, roles));
                    }

                    continue;
                }

                var email = Text(actor["email"]);
                var phone = Text(actor["phone"]);
                var first = Text(actor["first_name"]);
                var last = Text(actor["last_name"]);
                if (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(phone) && string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last))
                {
                    continue;
                }

                var completed = actor["has_completed"]?.Type == JTokenType.Boolean && actor.Value<bool>("has_completed");
                copy.Add(new PandaDocRecipientView(email, phone, first, last, completed, ParseTime(Text(actor["date_current_revision_signed"])), order, roles));
            }

            return copy.Count == 0 ? EmptyRecipients : copy;
        }

        private static IReadOnlyList<string> RolesOf(IEnumerable<string>? roles, string? role)
        {
            var copy = new List<string>();
            if (roles != null)
            {
                foreach (var item in roles)
                {
                    if (!string.IsNullOrEmpty(item))
                    {
                        copy.Add(item);
                    }
                }
            }

            if (copy.Count == 0 && !string.IsNullOrEmpty(role))
            {
                copy.Add(role);
            }

            return copy.Count == 0 ? EmptyTags : copy;
        }

        private static IReadOnlyList<string> RolesOf(JArray? roles, string? role)
        {
            var values = new List<string>();
            if (roles != null)
            {
                foreach (var item in roles)
                {
                    var text = Text(item);
                    if (!string.IsNullOrEmpty(text))
                    {
                        values.Add(text);
                    }
                }
            }

            return RolesOf(values, role);
        }

        private void SetModified(string? text)
        {
            ModifiedAt = ParseTime(text);
            if (ModifiedAt != null)
            {
                ModifiedKey = PandaDocTime.ToSecond(ModifiedAt.Value);
                return;
            }

            ModifiedKey = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        private void ApplyMoney()
        {
            Amount = TryAmount(GrandTotal);
        }

        private static decimal? TryAmount(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : null;
        }

        internal string? ModifiedKey { get; private set; }

        private static IReadOnlyList<PandaDocFieldAnswer> CopyFields(IEnumerable<Field>? fields)
        {
            if (fields == null)
            {
                return EmptyFields;
            }

            var copy = new List<PandaDocFieldAnswer>();
            foreach (var field in fields)
            {
                if (field == null || string.IsNullOrWhiteSpace(field.Name))
                {
                    continue;
                }

                copy.Add(new PandaDocFieldAnswer(field.Name.Trim(), Wire(field.Type), Display(field.Value)));
            }

            return copy.Count == 0 ? EmptyFields : copy;
        }

        private static IReadOnlyList<PandaDocFieldAnswer> CopyFieldTokens(JToken? fields)
        {
            if (fields == null || fields.Type == JTokenType.Null)
            {
                return EmptyFields;
            }

            var copy = new List<PandaDocFieldAnswer>();
            if (fields is JArray array)
            {
                foreach (var item in array)
                {
                    if (item is not JObject obj)
                    {
                        continue;
                    }

                    var name = Text(obj["name"]) ?? Text(obj["field_id"]);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    copy.Add(new PandaDocFieldAnswer(name.Trim(), Text(obj["type"]), Display(obj["value"])));
                }
            }
            else if (fields is JObject map)
            {
                foreach (var property in map.Properties())
                {
                    if (string.IsNullOrWhiteSpace(property.Name))
                    {
                        continue;
                    }

                    if (property.Value is JObject obj)
                    {
                        var name = Text(obj["name"]) ?? property.Name.Trim();
                        copy.Add(new PandaDocFieldAnswer(name, Text(obj["type"]), Display(obj["value"])));
                        continue;
                    }

                    copy.Add(new PandaDocFieldAnswer(property.Name.Trim(), null, Display(property.Value)));
                }
            }

            return copy.Count == 0 ? EmptyFields : copy;
        }

        private static string? Wire(DocumentFieldTypeEnum? type)
        {
            return type switch
            {
                null => null,
                DocumentFieldTypeEnum.Checkbox => "checkbox",
                DocumentFieldTypeEnum.CollectFile => "collect_file",
                DocumentFieldTypeEnum.Date => "date",
                DocumentFieldTypeEnum.Dropdown => "dropdown",
                DocumentFieldTypeEnum.Initials => "initials",
                DocumentFieldTypeEnum.PaymentDetails => "payment_details",
                DocumentFieldTypeEnum.RadioButtons => "radio_buttons",
                DocumentFieldTypeEnum.Signature => "signature",
                DocumentFieldTypeEnum.Stamp => "stamp",
                DocumentFieldTypeEnum.Text => "text",
                _ => null
            };
        }

        private static string? Display(object? value)
        {
            if (value == null)
            {
                return null;
            }

            if (value is JValue jValue)
            {
                return Display(jValue.Value);
            }

            if (value is JToken token)
            {
                if (token.Type == JTokenType.Null)
                {
                    return null;
                }

                return token.ToString(Formatting.None);
            }

            return value switch
            {
                string text => text,
                bool flag => flag ? "true" : "false",
                DateTime date => FormatUtc(date),
                DateTimeOffset offset => FormatUtc(offset.UtcDateTime),
                byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => Convert.ToString(value, CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            };
        }

        private static int? WholeNumber(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            if (token.Type == JTokenType.Integer)
            {
                try
                {
                    return token.Value<int?>();
                }
                catch (OverflowException)
                {
                    return null;
                }
            }

            if (token.Type == JTokenType.Float)
            {
                var number = token.Value<double>();
                if (number == Math.Truncate(number) && number >= int.MinValue && number <= int.MaxValue)
                {
                    return (int)number;
                }
            }

            return null;
        }

        private static string? MoneyText(JToken? token)
        {
            if (token is JObject obj)
            {
                return Text(obj["amount"]);
            }

            return Text(token);
        }

        private static string? DateText(JToken token)
        {
            if (token is not JValue value)
            {
                return null;
            }

            if (value.Value is DateTime date)
            {
                return FormatUtc(date);
            }

            if (value.Value is DateTimeOffset offset)
            {
                return FormatUtc(offset.UtcDateTime);
            }

            return null;
        }

        private static string FormatUtc(DateTime when)
        {
            try
            {
                var utc = when.Kind == DateTimeKind.Local ? when.ToUniversalTime() : DateTime.SpecifyKind(when, DateTimeKind.Utc);
                return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException)
            {
                return when.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
            }
        }

        private static string? Text(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Object || token.Type == JTokenType.Array)
            {
                return null;
            }

            var text = token.Type == JTokenType.String
                ? token.Value<string>()
                : token.Type == JTokenType.Date
                    ? DateText(token)
                    : token.ToString(Newtonsoft.Json.Formatting.None);
            return string.IsNullOrEmpty(text) ? null : text;
        }

    }

}
