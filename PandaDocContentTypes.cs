using System;
using System.Collections.Generic;
using System.IO;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Maps a file name to the media type sent with an upload.
    /// The table covers the file types PandaDoc accepts, so the SDK does not need the ASP.NET Core shared framework.
    /// </summary>
    public static class PandaDocContentTypes
    {

        /// <summary>Sent when the extension is missing or not in the table.</summary>
        public const string Fallback = "application/octet-stream";

        private static readonly Dictionary<string, string> ByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".doc"] = "application/msword",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".dotx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.template",
            [".rtf"] = "application/rtf",
            [".odt"] = "application/vnd.oasis.opendocument.text",
            [".txt"] = "text/plain",
            [".md"] = "text/markdown",
            [".markdown"] = "text/markdown",
            [".htm"] = "text/html",
            [".html"] = "text/html",
            [".csv"] = "text/csv",
            [".json"] = "application/json",
            [".xml"] = "application/xml",
            [".xls"] = "application/vnd.ms-excel",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".ppt"] = "application/vnd.ms-powerpoint",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".bmp"] = "image/bmp",
            [".tif"] = "image/tiff",
            [".tiff"] = "image/tiff",
            [".webp"] = "image/webp",
            [".svg"] = "image/svg+xml",
            [".zip"] = "application/zip"
        };

        /// <summary>Returns the media type for <paramref name="path"/>, or <see cref="Fallback"/> when the extension is unknown.</summary>
        public static string GetMimeType(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Fallback;
            }

            string extension;
            try
            {
                extension = Path.GetExtension(path.Trim());
            }
            catch (ArgumentException)
            {
                return Fallback;
            }

            return !string.IsNullOrEmpty(extension) && ByExtension.TryGetValue(extension, out var type) ? type : Fallback;
        }

    }

}
