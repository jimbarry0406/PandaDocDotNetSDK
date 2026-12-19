using System.Text.Json;
using PandaDocDotNetSDK;

var apiKey = LoadApiKey();
using var client = PandaDocClient.ForSandbox(apiKey);

var templates = await client.ListTemplatesAsync(new ListTemplatesInput { Count = 5, Page = 1 });
var templateItems = templates.Results?.Take(5).ToList() ?? new List<TemplateCreateResponse>();
Console.WriteLine($"templates returned: {templateItems.Count}");
foreach (var template in templateItems)
{
    Console.WriteLine($"  template {template.Id} {template.Name}");
}

var first = templateItems.FirstOrDefault();
if (first == null || string.IsNullOrEmpty(first.Id))
{
    Console.WriteLine("no templates in this workspace");
    return;
}

var details = await client.DetailsTemplateAsync(new DetailsTemplateInput { TemplateId = first.Id });
var roles = details.Roles?.Select(role => role.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).ToList()
    ?? new List<string>();
Console.WriteLine($"template details: {details.Id} {details.Name} roles={roles.Count}");

var created = await client.CreateDocumentOnceAsync(new CreateDocumentInput
{
    Body = new DocumentCreateRequest
    {
        Name = "SDK generation smoke " + DateTime.UtcNow.ToString("yyyyMMddHHmmss"),
        TemplateUuid = details.Id,
        Recipients = BuildRecipients(roles),
        Tags = new System.Collections.ObjectModel.Collection<string> { "sdk-smoke" },
        Tokens = new System.Collections.ObjectModel.Collection<TokenValue>
        {
            new TokenValue { Name = "Smoke.Token", Value = "ok" }
        }
    }
}, token: "template-smoke-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
Console.WriteLine($"created document: id={created.Id} uuid={created.Uuid} status={created.Status}");

var status = await PollUntilDraft(client, created.Id!);
Console.WriteLine($"document status: {status.Status}");

var document = await client.DetailsDocumentAsync(new DetailsDocumentInput { DocumentId = created.Id! });
Console.WriteLine($"document details: {document.Name} status={document.Status} recipients={document.Recipients?.Count.ToString() ?? "null"}");

var documents = await client.ListDocumentsAsync(new ListDocumentsInput { Count = 5, Page = 1 });
Console.WriteLine($"documents returned: {documents.Results?.Count.ToString() ?? "null"}");
foreach (var item in documents.Results?.Take(5) ?? Array.Empty<DocumentListItem>())
{
    Console.WriteLine($"  document {item.Id} {item.Status} {item.Name}");
}

static System.Collections.ObjectModel.Collection<CreateDocumentActor> BuildRecipients(IReadOnlyList<string> roleNames)
{
    var recipients = new System.Collections.ObjectModel.Collection<CreateDocumentActor>();
    if (roleNames.Count == 0)
    {
        recipients.Add(new CreateDocumentActor { Email = "sdk-smoke@example.com", SigningOrder = 1 });
        return recipients;
    }

    var order = 1;
    foreach (var roleName in roleNames)
    {
        recipients.Add(new CreateDocumentActor
        {
            Email = $"sdk-smoke+{order}@example.com",
            Role = roleName,
            SigningOrder = order
        });
        order++;
    }

    return recipients;
}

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
