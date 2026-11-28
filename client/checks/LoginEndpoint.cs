#:sdk Microsoft.NET.Sdk.Web
#:project ../SmartCloud.Core.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SmartCloud.Client;

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
int recoveredAttempts = 0, unavailableAttempts = 0, unauthorizedAttempts = 0, canceledAttempts = 0;
const long OlderUsedBytes = 14_004_313_216, NewerUsedBytes = 14_596_779_650;
int driveReads = 0;
app.MapPost("/", () => Results.Text("<html>Portal</html>", "text/html"));
app.MapPost("/clientAPI.do", Reply);
app.MapPost("/{scenario}/clientAPI.do", Reply);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await app.StartAsync(timeout.Token);
var root = new Uri(app.Urls.Single());
var storage = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
foreach (var endpoint in new[] { root, new Uri(root, "site/clientAPI.do") })
{
    using var catalog = new AccountCatalog(endpoint, false, storage);
    var account = await EnrollAsync(catalog, timeout.Token);
    long?[] expectedUsed = endpoint == root ? [OlderUsedBytes, NewerUsedBytes, null, 0, null] : [0];
    foreach (long? expected in expectedUsed)
    {
        var drives = await catalog.GetDrivesAsync(account.Id, timeout.Token);
        if (account.Nickname != "Loopback account" || drives is not
            [{ IsPersonal: true, DiskId: 42 }, { IsPersonal: true, DiskId: 43, UsedBytes: 4096 }, { IsPersonal: false, UsedBytes: null }])
            throw new InvalidOperationException("Enrollment did not return separately scoped personal and shared drives.");
        if (drives[0].UsedBytes != expected)
            throw new InvalidOperationException("Personal usage did not match the current disk's byte count or missing-value state.");
        long? total = await catalog.GetStorageTotalBytesAsync(account.Id, timeout.Token);
        if (total != (endpoint == root ? 30L << 30 : 41L << 30))
            throw new InvalidOperationException("Account capacity was not read independently from the profile in KiB.");
    }
}
if (recoveredAttempts != 6)
    throw new InvalidOperationException("Login did not recover from generic protocol rejections on the sixth attempt.");

using (var catalog = CreateCatalog("unavailable"))
{
    try
    {
        await EnrollAsync(catalog, timeout.Token);
        throw new InvalidOperationException("A persistently unavailable server accepted login.");
    }
    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable) { }
    if (unavailableAttempts != 6 || catalog.Accounts.Count != 0)
        throw new InvalidOperationException("Login exceeded its retry budget or published an account on failure.");
}

using (var catalog = CreateCatalog("unauthorized"))
{
    try
    {
        await EnrollAsync(catalog, timeout.Token);
        throw new InvalidOperationException("An unauthorized login was accepted.");
    }
    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { }
    if (unauthorizedAttempts != 1)
        throw new InvalidOperationException("An explicit authorization failure was retried.");
}

using (var catalog = CreateCatalog("canceled"))
using (var cancelRetry = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
{
    catalog.Diagnostic += message =>
    {
        if (message.StartsWith("login retry ", StringComparison.Ordinal))
            cancelRetry.Cancel();
    };
    try
    {
        await EnrollAsync(catalog, cancelRetry.Token);
        throw new InvalidOperationException("A canceled login completed.");
    }
    catch (OperationCanceledException) when (cancelRetry.IsCancellationRequested && !timeout.IsCancellationRequested) { }
    if (canceledAttempts != 1 || catalog.Accounts.Count != 0)
        throw new InvalidOperationException("Login was retried or published after cancellation.");
}
Console.WriteLine("Enrollment, drive listing, quota conversion, and login retry checks passed.");

AccountCatalog CreateCatalog(string scenario) => new(new Uri(root, $"{scenario}/clientAPI.do"), false, storage);
static Task<CloudAccount> EnrollAsync(AccountCatalog catalog, CancellationToken ct) =>
    catalog.EnrollAsync("test-user", "loopback-only", null, false, ct);

async Task<IResult> Reply(HttpRequest request, CancellationToken ct)
{
    var form = await request.ReadFormAsync(ct);
    string module = form["moduleid"].ToString();
    string? scenario = request.RouteValues["scenario"] as string;
    if (module == "2001")
    {
        switch (scenario)
        {
            case "site" when Interlocked.Increment(ref recoveredAttempts) <= 5:
                return Envelope("null", result: 0);
            case "unavailable":
                Interlocked.Increment(ref unavailableAttempts);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            case "unauthorized":
                Interlocked.Increment(ref unauthorizedAttempts);
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            case "canceled":
                Interlocked.Increment(ref canceledAttempts);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
    var data = module switch
    {
        "0000" => "0",
        "0001" or "1001" => "{}",
        "2001" => """{"userid":7,"username":"Loopback account"}""",
        "2002" => DriveList(scenario == "site" ? 0 : Interlocked.Increment(ref driveReads) switch
        {
            1 => OlderUsedBytes, 2 => NewerUsedBytes, 3 => null, 4 => 0, _ => -1,
        }),
        "2006" when scenario == "site" => JsonSerializer.Serialize("""{"userid":7,"disksize":42991616}"""),
        "2006" => """{"userid":7,"disksize":"31457280","usesize":"524288"}""",
        _ => null
    };
    return data is null ? Results.BadRequest() : Envelope(data);
}

static string DriveList(long? used)
{
    string usage = used is long bytes ? FormattableString.Invariant($",\"usersize\":{bytes}") : "";
    return $$"""
        [{"letter":"A","typename":"我的云盘","disks":[
          {"diskid":"42","diskname":"Test","disksize":21474836480{{usage}}},
          {"diskid":"43","diskname":"Other personal","usersize":4096}
        ]},{"letter":"B","typename":"Shared","disks":[{"diskid":"44","diskname":"Shared","usersize":8192}]}]
        """;
}

static IResult Envelope(string data, int result = 1)
{
    using var aes = Aes.Create();
    aes.Key = "8888888888888888"u8.ToArray();
    var body = System.Text.Encoding.UTF8.GetBytes($$"""{"result":"{{result}}","data":{{data}}}""");
    return Results.Text(Convert.ToHexString(aes.EncryptCbc(body, "6666666666666666"u8, PaddingMode.PKCS7)));
}
