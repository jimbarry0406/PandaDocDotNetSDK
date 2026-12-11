using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        public Task<PandaDocFile> DownloadDocumentStreamAsync(DownloadDocumentInput input, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (string.IsNullOrWhiteSpace(input.DocumentId))
            {
                throw new ArgumentException("A document id is required.", nameof(input));
            }

            var url = new StringBuilder(_documentDownloadAndExport.BaseUrl);
            url.Append("public/v1/documents/");
            url.Append(Uri.EscapeDataString(input.DocumentId));
            url.Append("/download");
            AppendQuery(url, "watermark_color", input.WatermarkColor);
            AppendQuery(url, "watermark_font_size", input.WatermarkFontSize?.ToString(CultureInfo.InvariantCulture));
            AppendQuery(url, "watermark_opacity", input.WatermarkOpacity == null ? null : Convert.ToString(input.WatermarkOpacity.Value, CultureInfo.InvariantCulture));
            AppendQuery(url, "watermark_text", input.WatermarkText);
            AppendQuery(url, "separate_files", BoolText(input.SeparateFiles));
            return SendFileAsync(url.ToString(), "application/pdf", "/public/v1/documents/{document_id}/download", cancellationToken);
        }

        public Task<PandaDocFile> DownloadProtectedDocumentStreamAsync(DownloadProtectedDocumentInput input, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (string.IsNullOrWhiteSpace(input.DocumentId))
            {
                throw new ArgumentException("A document id is required.", nameof(input));
            }

            var url = new StringBuilder(_documentDownloadAndExport.BaseUrl);
            url.Append("public/v1/documents/");
            url.Append(Uri.EscapeDataString(input.DocumentId));
            url.Append("/download-protected");
            AppendQuery(url, "separate_files", BoolText(input.SeparateFiles));
            return SendFileAsync(url.ToString(), "application/pdf", "/public/v1/documents/{document_id}/download-protected", cancellationToken);
        }

        public Task<PandaDocFile> DownloadDocumentAttachmentStreamAsync(DownloadDocumentAttachmentInput input, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (string.IsNullOrWhiteSpace(input.DocumentId) || string.IsNullOrWhiteSpace(input.AttachmentId))
            {
                throw new ArgumentException("A document id and an attachment id are required.", nameof(input));
            }

            var url = new StringBuilder(_documentAttachments.BaseUrl);
            url.Append("public/v1/documents/");
            url.Append(Uri.EscapeDataString(input.DocumentId));
            url.Append("/attachments/");
            url.Append(Uri.EscapeDataString(input.AttachmentId));
            url.Append("/download");
            return SendFileAsync(url.ToString(), "application/*", "/public/v1/documents/{document_id}/attachments/{attachment_id}/download", cancellationToken);
        }

        private async Task<PandaDocFile> SendFileAsync(string url, string accept, string path, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse(accept));
            request.Options.Set(PandaDocFile.StreamFile, true);
            HttpResponseMessage response;
            using (PandaDocCall.Enter("GET", path))
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                var timeout = Options.PolicyFor(PandaDocRetryClass.Download).AttemptTimeout;
                return await PandaDocFile.CreateAsync(response, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private static void AppendQuery(StringBuilder url, string name, string? value)
        {
            if (value == null)
            {
                return;
            }

            url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?');
            url.Append(Uri.EscapeDataString(name));
            url.Append('=');
            url.Append(Uri.EscapeDataString(value));
        }

        private static string? BoolText(bool? value)
        {
            if (value == null)
            {
                return null;
            }

            return value.Value ? "true" : "false";
        }

    }

}
