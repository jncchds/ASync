// What App Store Connect knows of the iOS app's TestFlight builds, on any system. Only reads, never changes anything there.
// .github/workflows/ios.yml takes the version to upload from it, .github/workflows/testflight-refresh.yml the newest build's age.
//
//   dotnet run scripts/testflight.cs -- status                        the newest build, its age and expiry, how testers get builds
//   dotnet run scripts/testflight.cs -- next --version 1.0.0        prints the version to upload: that one, or the next free build of it
//   dotnet run scripts/testflight.cs -- due --days 79                 prints true when the newest build is older than that, else false
//
// Versions are X.Y.Z: TestFlight's version is X.Y and its build number X.Y.Z. A release has Z = 0; the same release built again, when
// its build expires, only raises Z: "1.0 (1.0.1)". It never goes into VERSION or a tag (the next release raises Y).
//
// The key (App Store Connect API, .p8): APPSTORE_API_KEY_ID, APPSTORE_API_ISSUER_ID and APPSTORE_API_KEY_P8 (its text), as in the
// GitHub secrets. Results go to stdout, explanations to stderr. No names of people or groups are printed: the CI logs are public.
#:property TargetFramework=net10.0
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

const string BundleId = "ua.pp.chds.async";

string? Opt(string name) => Array.IndexOf(args, "--" + name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
try { return await RunAsync(args.FirstOrDefault()); }
catch (Failure e)
{
    Console.Error.WriteLine($"✗ {e.Message}");
    return 1;
}

async Task<int> RunAsync(string? command)
{
    if (command is not ("status" or "next" or "due"))
    {
        Console.Error.WriteLine("usage: dotnet run scripts/testflight.cs -- status | next --version X.Y.Z | due --days N");
        return 2;
    }
    using var key = ECDsa.Create();
    key.ImportFromPem(Env("APPSTORE_API_KEY_P8"));
    using var http = new HttpClient { BaseAddress = new Uri("https://api.appstoreconnect.apple.com") };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, Env("APPSTORE_API_KEY_ID"), Env("APPSTORE_API_ISSUER_ID")));

    var app = (string?)(await GetAsync(http, $"/v1/apps?filter[bundleId]={BundleId}")).FirstOrDefault(a => (string?)a["attributes"]?["bundleId"] == BundleId)?["id"]
              ?? throw new Failure($"App Store Connect has no app for {BundleId}.");

    if (command == "next")
    {
        if (!Version.TryParse(Opt("version"), out var version) || version.Build < 0 || version.Revision >= 0) throw new Failure("next needs --version X.Y.Z.");
        // The app's builds in every state, newest first: Apple never takes a number twice.
        var taken = (await GetAsync(http, $"/v1/builds?filter[app]={app}&sort=-uploadedDate&fields[builds]=version,uploadedDate&limit=200"))
            .Select(b => Version.TryParse((string?)b["attributes"]?["version"], out var v) && v.Major == version.Major && v.Minor == version.Minor ? v.Build : -1)
            .DefaultIfEmpty(-1).Max();
        var next = new Version(version.Major, version.Minor, Math.Max(version.Build, taken + 1));
        Console.Error.WriteLine(next == version ? $"{version} is not in TestFlight yet." : $"{version.ToString(2)} is in TestFlight up to build {version.ToString(2)}.{taken}: the next is {next}.");
        Console.WriteLine(next);
        return 0;
    }

    var newest = (await GetAsync(http, $"/v1/builds?filter[app]={app}&filter[processingState]=VALID&sort=-uploadedDate&limit=1&fields[builds]=version,uploadedDate,expirationDate,expired"))
        .FirstOrDefault()?["attributes"];
    var now = DateTimeOffset.UtcNow;
    var age = newest is null ? (double?)null : (now - Date(newest["uploadedDate"])).TotalDays;
    Console.Error.WriteLine(newest is null
        ? "TestFlight has no build."
        : string.Create(CultureInfo.InvariantCulture, $"The newest build ({(string?)newest["version"]}) was uploaded {Date(newest["uploadedDate"]):yyyy-MM-dd}, {age:0.0} days ago; it expires {Date(newest["expirationDate"]):yyyy-MM-dd}."));
    if (command == "due")
    {
        if (!double.TryParse(Opt("days"), CultureInfo.InvariantCulture, out var days)) throw new Failure("due needs --days.");
        // Without any build nothing was ever published, so there is nothing to keep alive.
        Console.WriteLine(age > days ? "true" : "false");
        return 0;
    }
    var groups = await GetAsync(http, $"/v1/betaGroups?filter[app]={app}&limit=200");
    bool Is(JsonNode g, string attribute) => (bool?)g["attributes"]?[attribute] == true;
    Console.Error.WriteLine($"Tester groups: {groups.Count(g => Is(g, "isInternalGroup"))} internal ({groups.Count(g => Is(g, "isInternalGroup") && Is(g, "hasAccessToAllBuilds"))} get every build by themselves), {groups.Count(g => !Is(g, "isInternalGroup"))} external.");
    return 0;
}

static DateTimeOffset Date(JsonNode? value) => DateTimeOffset.Parse((string?)value ?? throw new Failure("App Store Connect's answer has no date."), CultureInfo.InvariantCulture);

static string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new Failure($"{name} is not set.");

// As in apple-signing.cs (a file-based program cannot share code with another).
static string Token(ECDsa key, string keyId, string issuer)
{
    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static byte[] Json(JsonObject o) => Encoding.UTF8.GetBytes(o.ToJsonString());
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var signed = B64(Json(new JsonObject { ["alg"] = "ES256", ["kid"] = keyId, ["typ"] = "JWT" })) + "." +
                 B64(Json(new JsonObject { ["iss"] = issuer, ["iat"] = now - 60, ["exp"] = now + 900, ["aud"] = "appstoreconnect-v1" }));
    return $"{signed}.{B64(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256))}";
}

// The answer's data; three tries, since a failed check would only be made again days later.
static async Task<List<JsonNode>> GetAsync(HttpClient http, string path)
{
    for (var attempt = 1; ; attempt++)
    {
        string problem;
        try
        {
            using var response = await http.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return [.. JsonNode.Parse(text)!["data"]!.AsArray().Select(n => n!)];
            problem = $"{path.Split('?')[0]}: {(int)response.StatusCode} {text}";
            if ((int)response.StatusCode is >= 400 and < 500 and not 429) throw new Failure(problem);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { problem = $"{path.Split('?')[0]}: {e.Message}"; }
        if (attempt == 3) throw new Failure(problem);
        await Task.Delay(TimeSpan.FromSeconds(20 * attempt));
    }
}

internal sealed class Failure(string message) : Exception(message);
