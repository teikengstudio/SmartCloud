#:sdk Microsoft.NET.Sdk.Web
#:project ../SmartCloud.Core.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false

using System.Security.Cryptography;
using System.Text;
using SmartCloud.Client;

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
app.MapPost("/clientAPI.do", Reply);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await app.StartAsync(timeout.Token);
using var catalog = new AccountCatalog(new Uri(app.Urls.Single()), false, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
var account = await catalog.EnrollAsync("test-user", "loopback-only", null, false, timeout.Token);
var content = new CloudContent(catalog);
var folder = new CloudFolder(account.Id, 42, 0);
var entries = await content.RefreshAsync(folder, timeout.Token);
var legacy = entries.Single(entry => entry.Id == 8);
if (legacy.Metadata is not { Modified: null } || legacy.Metadata.GetListingDate() != new DateTime(2031, 1, 3) ||
    entries.Single(entry => entry.Id == 7).Metadata.GetListingDate() != new DateTime(2031, 1, 1))
    throw new InvalidOperationException("Legacy listings did not fall back to their creation dates.");
if (!entries.OrderBy(entry => entry.Metadata.GetListingSortDate()).Select(entry => entry.Id).SequenceEqual(new long[] { 7, 8, 10, 9 }))
    throw new InvalidOperationException("Listing dates did not sort chronologically across wire formats.");
var metadata = await content.GetFileMetadataAsync(folder, legacy, timeout.Token);
if (metadata.Created != legacy.Created || metadata.Modified != new DateTime(2031, 1, 2, 12, 0, 0, DateTimeKind.Utc))
    throw new InvalidOperationException("File details did not keep creation and explicit modification dates separate.");
Console.WriteLine("Listing date fallback, chronological sorting, and file metadata checks passed.");

static async Task<IResult> Reply(HttpRequest request, CancellationToken ct)
{
    var form = await request.ReadFormAsync(ct);
    string? data = form["moduleid"].ToString() switch
    {
        "0000" => "0",
        "0001" or "1001" => "{}",
        "2001" => """{"userid":7,"username":"Listing test"}""",
        "4006" => """[{"folderid":"7","foldername":"Folder","createdate":"2031-01-01 00:00:00"}]""",
        "3013" => """
            [{"fileid":"8","filename":"Z.docx","createdate":"2031-01-03 00:00:00","validdate":"2030-01-01 00:00:00"},
             {"fileid":"9","filename":"A.docx","createdate":"2031-01-05 00:00:00","validdate":"2029-01-01 00:00:00"},
             {"fileid":"10","filename":"B.docx","createdate":"2031-01-07 00:00:00","modifydate":"invalid","modified":"2031-01-04T02:00:00+02:00"}]
            """,
        "3007" => """{"fileid":"8","modifydate":"2031-01-02T12:00:00Z"}""",
        _ => null
    };
    if (data is null) return Results.BadRequest();
    using var aes = Aes.Create();
    aes.Key = "8888888888888888"u8.ToArray();
    var body = Encoding.UTF8.GetBytes($$"""{"result":"1","data":{{data}}}""");
    return Results.Text(Convert.ToHexString(aes.EncryptCbc(body, "6666666666666666"u8, PaddingMode.PKCS7)));
}
