using System.Text.Json;
using PandaDocDotNetSDK;

var apiKey = LoadApiKey();
var filePath = Path.Combine(AppContext.BaseDirectory, "test.docx");
if (!File.Exists(filePath))
{
    throw new FileNotFoundException("Missing test.docx next to the console app.", filePath);
}

using var client = PandaDocClient.ForSandbox(apiKey);
await using var stream = File.OpenRead(filePath);
var created = await client.CreateDocumentFromUploadOnceAsync(new CreateDocumentFromUploadInput
{
    File = new FileParameter(stream, Path.GetFileName(filePath), PandaDocContentTypes.GetMimeType(filePath)),
    Data = new DocumentCreateByPdfRequest
    {
        Name = "SDK file smoke " + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
        ParseFormFields = true,
        Recipients = new System.Collections.ObjectModel.Collection<CreateDocumentActor>
        {
            new CreateDocumentActor
            {
                Email = "sdk-smoke@example.com",
                Role = "user",
                SigningOrder = 1
            }
        },
        Tags = new System.Collections.ObjectModel.Collection<string> { "sdk-smoke", "file" }
    }
}, token: "file-smoke-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
Console.WriteLine($"created document: id={created.Id} uuid={created.Uuid} status={created.Status}");

var status = await PollUntilDraft(client, created.Id!);
Console.WriteLine($"document status: {status.Status}");

static Task<PandaDocDocumentView> PollUntilDraft(PandaDocClient client, string documentId)
{
    // Polls at the pace the status quota allows and returns the typed view.
    return client.WaitForDocumentAsync(documentId, DocumentStatusEnum.DocumentDraft, TimeSpan.FromMinutes(2));
}

static string LoadApiKey()
{
    var fromEnvironment = Environment.GetEnvironmentVariable("PANDADOC_API_KEY");
    if (!string.IsNullOrWhiteSpace(fromEnvironment))
    {
        return fromEnvironment.Trim();
    }

    var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (directory != null)
    {
        var local = Path.Combine(directory.FullName, "client_setup.local.json");
        if (File.Exists(local))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(local));
            var key = document.RootElement.GetProperty("PandaDocApiKey").GetString();
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key.Trim();
            }
        }

        directory = directory.Parent;
    }

    throw new FileNotFoundException("Set PANDADOC_API_KEY or add gitignored client_setup.local.json");
}
