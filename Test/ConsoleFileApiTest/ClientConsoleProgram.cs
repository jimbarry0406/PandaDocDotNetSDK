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

// Finds the sandbox API key: the PANDADOC_API_KEY environment variable, or client_setup.local.json in this folder or any folder above it.
// Any setup problem prints how to fix it and exits, instead of showing a stack trace.
static string LoadApiKey()
{
    const string KeyFile = "client_setup.local.json";
    const string ExampleFile = "client_setup.local.example.json";
    const string Placeholder = "paste-your-sandbox-api-key-here";

    var fromEnvironment = Environment.GetEnvironmentVariable("PANDADOC_API_KEY");
    if (!string.IsNullOrWhiteSpace(fromEnvironment))
    {
        return fromEnvironment.Trim();
    }

    var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (directory != null)
    {
        var path = Path.Combine(directory.FullName, KeyFile);
        if (File.Exists(path))
        {
            string? key = null;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("PandaDocApiKey", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    key = value.GetString();
                }
            }
            catch (JsonException)
            {
                SetupError($"{path} is not valid JSON. It should look like {ExampleFile}: {{ \"PandaDocApiKey\": \"your key\" }}");
            }

            if (string.IsNullOrWhiteSpace(key) || key.Trim() == Placeholder)
            {
                SetupError($"{path} has no API key yet. Replace \"{Placeholder}\" with your sandbox key.");
            }

            return key!.Trim();
        }

        directory = directory.Parent;
    }

    SetupError($"No PandaDoc API key found. From the repository folder, copy {ExampleFile} to {KeyFile} and paste in your sandbox key, "
        + "or set the PANDADOC_API_KEY environment variable.");
    return "";
}

[System.Diagnostics.CodeAnalysis.DoesNotReturn]
static void SetupError(string message)
{
    Console.Error.WriteLine(message);
    Console.Error.WriteLine("Get a sandbox key from the Developer Dashboard in your PandaDoc account settings. See \"Running the samples\" in README.md.");
    Environment.Exit(1);
}
