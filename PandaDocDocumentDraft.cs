using System;
using System.Collections.Generic;
using System.IO;

namespace PandaDocDotNetSDK
{

    /// <summary>A recipient placed on a template, a file, or a markdown create.</summary>
    public sealed class PandaDocRecipientDraft
    {

        public string? Email { get; set; }

        public string? Phone { get; set; }

        public string? FirstName { get; set; }

        public string? LastName { get; set; }

        public string? Role { get; set; }

        public int? SigningOrder { get; set; }

    }

    /// <summary>One template token.</summary>
    public readonly struct PandaDocTokenDraft
    {

        public PandaDocTokenDraft(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A token name is required.", nameof(name));
            }

            Name = name;
            Value = value;
        }

        public string Name { get; }

        public string? Value { get; }

    }

    /// <summary>
    /// Builds the create input the once-methods already accept.
    /// <see cref="BuildTemplate"/> sends a template id or a public file URL.
    /// <see cref="BuildUpload"/> and <see cref="BuildMarkdown"/> send a seekable stream.
    /// The once-method adds <c>sdk_request_id</c>. This builder does not.
    /// </summary>
    public sealed class PandaDocDocumentDraft
    {

        public string? Name { get; set; }

        public string? TemplateId { get; set; }

        public string? Url { get; set; }

        public string? FolderId { get; set; }

        public bool? ParseFormFields { get; set; }

        public bool? Editable { get; set; }

        public List<PandaDocRecipientDraft> Recipients { get; } = new List<PandaDocRecipientDraft>();

        public List<PandaDocTokenDraft> Tokens { get; } = new List<PandaDocTokenDraft>();

        public Dictionary<string, string> Metadata { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public List<string> Tags { get; } = new List<string>();

        public CreateDocumentInput BuildTemplate()
        {
            var hasTemplate = !string.IsNullOrWhiteSpace(TemplateId);
            var hasUrl = !string.IsNullOrWhiteSpace(Url);
            if (hasTemplate == hasUrl)
            {
                throw new ArgumentException("Set a template id or a file URL, and only one of them.");
            }

            return new CreateDocumentInput
            {
                Body = new DocumentCreateRequest
                {
                    Name = Name,
                    TemplateUuid = hasTemplate ? TemplateId : null,
                    Url = hasUrl ? Url : null,
                    FolderUuid = FolderId,
                    ParseFormFields = ParseFormFields,
                    Editable = Editable,
                    Recipients = RecipientsOf(),
                    Tokens = TokensOf(),
                    Metadata = MetadataOf(),
                    Tags = TagsOf()
                }
            };
        }

        public CreateDocumentFromUploadInput BuildUpload(Stream content, string fileName, string? contentType = null)
        {
            if (!string.IsNullOrWhiteSpace(TemplateId) || !string.IsNullOrWhiteSpace(Url))
            {
                throw new ArgumentException("A file upload does not use a template id or a URL.");
            }

            return new CreateDocumentFromUploadInput
            {
                File = FileOf(content, fileName, contentType),
                Data = new DocumentCreateByPdfRequest
                {
                    Name = Name,
                    FolderUuid = FolderId,
                    ParseFormFields = ParseFormFields,
                    Editable = Editable,
                    Recipients = RecipientsOf(),
                    Tokens = TokensOf(),
                    Metadata = MetadataOf(),
                    Tags = TagsOf()
                }
            };
        }

        public CreateDocumentFromMarkdownUploadInput BuildMarkdown(Stream content, string fileName, string? contentType = null)
        {
            if (!string.IsNullOrWhiteSpace(TemplateId) || !string.IsNullOrWhiteSpace(Url) || ParseFormFields != null || Editable != null)
            {
                throw new ArgumentException("A markdown upload does not use a template, a URL, parse_form_fields, or editable.");
            }

            return new CreateDocumentFromMarkdownUploadInput
            {
                File = FileOf(content, fileName, contentType),
                Data = new DocumentCreateByMarkdownRequest
                {
                    Name = Name,
                    FolderUuid = FolderId,
                    Recipients = RecipientsOf(),
                    Tokens = TokensOf(),
                    Metadata = MetadataOf(),
                    Tags = TagsOf()
                }
            };
        }

        private static FileParameter FileOf(Stream content, string fileName, string? contentType)
        {
            return PandaDocUploadFile.Create(content, fileName, contentType);
        }

        private ICollection<CreateDocumentActor>? RecipientsOf()
        {
            if (Recipients.Count == 0)
            {
                return null;
            }

            var actors = new List<CreateDocumentActor>(Recipients.Count);
            foreach (var recipient in Recipients)
            {
                if (recipient == null)
                {
                    throw new ArgumentException("A recipient is required.", nameof(Recipients));
                }

                if (string.IsNullOrWhiteSpace(recipient.Email) && string.IsNullOrWhiteSpace(recipient.Phone))
                {
                    throw new ArgumentException("A recipient needs an email or a phone number.", nameof(Recipients));
                }

                actors.Add(new CreateDocumentActor
                {
                    Email = recipient.Email,
                    Phone = recipient.Phone,
                    FirstName = recipient.FirstName,
                    LastName = recipient.LastName,
                    Role = recipient.Role,
                    SigningOrder = recipient.SigningOrder
                });
            }

            return actors;
        }

        private ICollection<TokenValue>? TokensOf()
        {
            if (Tokens.Count == 0)
            {
                return null;
            }

            var tokens = new List<TokenValue>(Tokens.Count);
            foreach (var token in Tokens)
            {
                if (string.IsNullOrWhiteSpace(token.Name))
                {
                    throw new ArgumentException("A token name is required.", nameof(Tokens));
                }

                tokens.Add(new TokenValue { Name = token.Name, Value = token.Value });
            }

            return tokens;
        }

        private IDictionary<string, object>? MetadataOf()
        {
            if (Metadata.Count == 0)
            {
                return null;
            }

            var copy = new Dictionary<string, object>(Metadata.Count, StringComparer.Ordinal);
            foreach (var pair in Metadata)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    throw new ArgumentException("A metadata key is required.", nameof(Metadata));
                }

                copy[pair.Key] = pair.Value ?? "";
            }

            return copy;
        }

        private ICollection<string>? TagsOf()
        {
            if (Tags.Count == 0)
            {
                return null;
            }

            var copy = new List<string>(Tags.Count);
            foreach (var tag in Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    copy.Add(tag);
                }
            }

            return copy.Count == 0 ? null : copy;
        }

    }

}
