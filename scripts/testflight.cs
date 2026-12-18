// The iOS app's TestFlight builds in App Store Connect, on any system. Only `release` and `upload` change anything there.
// .github/workflows/ios.yml takes the version to upload from it, docker-publish.yml uploads with it for a tag, and
// testflight-refresh.yml takes the newest build's age.
//
//   dotnet run scripts/testflight.cs -- status                        the newest build, its age and expiry, how testers get builds
//   dotnet run scripts/testflight.cs -- next --version 1.0.0        prints the version to upload: that one, or the next free build of it
//   dotnet run scripts/testflight.cs -- due --days 79                 prints true when the newest build is older than that, else false
//   dotnet run scripts/testflight.cs -- upload --version 1.0.0 --ipa FILE [--probe]
//        sends a signed .ipa to TestFlight (the build uploads API; no Mac). --probe: sends the file but takes the upload back
//        instead of handing it in, so no build appears
//   dotnet run scripts/testflight.cs -- release --version 1.0.0 --wait 60 [--dry-run]
//        gives an uploaded build to the public testers: waits (minutes) until Apple processed it, writes "What to Test" from
//        RELEASE_NOTES.md, adds it to every external group and submits it for TestFlight review; Apple then notifies the testers
//        once it is approved. Can be run again: it only does what is missing. --dry-run only reads and says what it would do
//        (with the newest build when that version is not there). Internal groups get every build by themselves.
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
    if (command is not ("status" or "next" or "due" or "release" or "upload"))
    {
        Console.Error.WriteLine("usage: dotnet run scripts/testflight.cs -- status | next --version X.Y.Z | due --days N | upload --version X.Y.Z --ipa FILE [--probe] | release --version X.Y.Z [--wait MINUTES] [--dry-run]");
        return 2;
    }
    using var key = ECDsa.Create();
    key.ImportFromPem(Env("APPSTORE_API_KEY_P8"));
    using var http = new HttpClient { BaseAddress = new Uri("https://api.appstoreconnect.apple.com") };
    void SignIn() => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, Env("APPSTORE_API_KEY_ID"), Env("APPSTORE_API_ISSUER_ID")));
    SignIn();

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

    if (command == "upload") return await UploadAsync(http, SignIn, app, Opt("version") ?? throw new Failure("upload needs --version X.Y.Z."),
        Opt("ipa") ?? throw new Failure("upload needs --ipa FILE."), args.Contains("--probe"));

    if (command == "release") return await ReleaseAsync(http, SignIn, app, Opt("version") ?? throw new Failure("release needs --version X.Y.Z."), args.Contains("--dry-run"));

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

    // What Apple's reviewers get to see; only whether it is filled in, never the text.
    void Filled(string what, JsonNode? attributes, params string[] names) =>
        Console.Error.WriteLine($"{what}: {string.Join(", ", names.Select(n => $"{n} {(attributes?[n]?.ToString() is { Length: > 0 } v ? (v is "true" or "false" ? v : "set") : "MISSING")}"))}.");
    Filled("Review details", (await GetOneAsync(http, $"/v1/apps/{app}/betaAppReviewDetail"))["attributes"],
        "contactFirstName", "contactLastName", "contactEmail", "contactPhone", "demoAccountRequired", "demoAccountName", "demoAccountPassword", "notes");
    foreach (var l in await GetAsync(http, $"/v1/apps/{app}/betaAppLocalizations"))
        Filled($"Test information ({(string?)l["attributes"]?["locale"]})", l["attributes"], "description", "feedbackEmail", "privacyPolicyUrl", "marketingUrl");
    return 0;
}

// An upload is announced, gets its file's parts and their addresses, and counts once the file is marked as uploaded.
async Task<int> UploadAsync(HttpClient http, Action signIn, string app, string version, string ipa, bool probe)
{
    void Say(string text) => Console.Error.WriteLine((probe ? "(probe) " : "") + text);
    var file = new FileInfo(ipa);
    if (!file.Exists) throw new Failure($"{ipa} does not exist.");
    if (!Version.TryParse(version, out var v) || v.Build < 0) throw new Failure("upload needs --version X.Y.Z.");

    var upload = await CreateAsync(http, "buildUploads", new JsonObject
    {
        ["cfBundleShortVersionString"] = v.ToString(2), ["cfBundleVersion"] = version, ["platform"] = "IOS",
    }, "app", "apps", app);
    var id = (string)upload["id"]!;
    var handedIn = false;
    try
    {
        var entry = await CreateAsync(http, "buildUploadFiles", new JsonObject
        {
            ["assetType"] = "ASSET", ["fileName"] = file.Name, ["fileSize"] = file.Length, ["uti"] = "com.apple.ipa",
        }, "buildUpload", "buildUploads", id);
        var parts = entry["attributes"]?["uploadOperations"]?.AsArray() ?? throw new Failure("App Store Connect gave no addresses for the file.");
        Say($"Sending {file.Length / 1e6:0.0} MB in {parts.Count} part(s).");
        using var plain = new HttpClient { Timeout = TimeSpan.FromMinutes(10) }; // the parts' addresses carry their own permission
        foreach (var part in parts) await SendPartAsync(plain, file, part!);
        if (probe)
        {
            Say("Every part was taken.");
            return 0;
        }
        signIn(); // a token lasts 15 minutes
        handedIn = true; // from here on Apple may have it, whatever the answer
        var fileId = (string)entry["id"]!;
        await SendAsync(http, HttpMethod.Patch, $"/v1/buildUploadFiles/{fileId}", Body("buildUploadFiles", fileId, new JsonObject { ["uploaded"] = true }));
    }
    finally
    {
        // Otherwise the number would stay taken by an upload that never ends.
        if (!handedIn)
        {
            using var response = await http.DeleteAsync($"/v1/buildUploads/{id}");
            Say($"The upload was taken back ({(int)response.StatusCode}).");
        }
    }

    // Apple looks at the file itself within a few minutes; the rest of its processing is waited for by `release`.
    for (var i = 0; i < 30; i++)
    {
        var state = (await GetOneAsync(http, $"/v1/buildUploads/{id}"))["attributes"]?["state"];
        var word = (string?)state?["state"];
        if (word == "FAILED") throw new Failure($"App Store Connect refused {version}: {state?["errors"]?.ToJsonString()}");
        if (word == "COMPLETE") break;
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (i % 20 == 19) signIn();
    }
    Say($"{version} is uploaded.");
    return 0;
}

static async Task SendPartAsync(HttpClient http, FileInfo file, JsonNode part)
{
    long offset = (long)part["offset"]!;
    var length = (int)(long)part["length"]!;
    var bytes = new byte[length];
    await using (var stream = file.OpenRead())
    {
        stream.Position = offset;
        await stream.ReadExactlyAsync(bytes);
    }
    for (var attempt = 1; ; attempt++)
    {
        string problem;
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod((string?)part["method"] ?? "PUT"), (string)part["url"]!) { Content = new ByteArrayContent(bytes) };
            foreach (var header in part["requestHeaders"]?.AsArray() ?? [])
                if (!request.Headers.TryAddWithoutValidation((string)header!["name"]!, (string?)header["value"]))
                    request.Content.Headers.TryAddWithoutValidation((string)header["name"]!, (string?)header["value"]);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return;
            problem = $"{(int)response.StatusCode}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { problem = e.GetType().Name; } // the message may hold the address
        if (attempt == 4) throw new Failure($"A part of the file was not taken: {problem}.");
        await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
    }
}

static async Task<JsonNode> CreateAsync(HttpClient http, string type, JsonObject attributes, string relation, string relatedType, string relatedId)
{
    var body = new JsonObject
    {
        ["data"] = new JsonObject
        {
            ["type"] = type, ["attributes"] = attributes,
            ["relationships"] = new JsonObject { [relation] = new JsonObject { ["data"] = new JsonObject { ["type"] = relatedType, ["id"] = relatedId } } },
        },
    };
    var (status, text) = await TrySendAsync(http, HttpMethod.Post, $"/v1/{type}", body);
    return status is >= 200 and < 300 ? JsonNode.Parse(text)!["data"]! : throw new Failure($"POST /v1/{type}: {status} {text}");
}

async Task<int> ReleaseAsync(HttpClient http, Action signIn, string app, string version, bool dryRun)
{
    void Say(string text) => Console.Error.WriteLine((dryRun ? "(dry run) " : "") + text);
    if (!double.TryParse(Opt("wait") ?? "0", CultureInfo.InvariantCulture, out var minutes)) throw new Failure("--wait needs minutes.");
    var until = DateTimeOffset.UtcNow.AddMinutes(minutes);
    JsonNode? build;
    while (true)
    {
        var builds = await GetAsync(http, $"/v1/builds?filter[app]={app}&sort=-uploadedDate&fields[builds]=version,processingState,uploadedDate&limit=200");
        build = builds.FirstOrDefault(b => (string?)b["attributes"]?["version"] == version) ?? (dryRun ? builds.FirstOrDefault() : null);
        var processing = (string?)build?["attributes"]?["processingState"];
        if (processing == "VALID") break;
        if (processing is "FAILED" or "INVALID") throw new Failure($"Apple could not process build {version} ({processing}): the account's holder has an e-mail with the reason.");
        if (DateTimeOffset.UtcNow >= until) throw new Failure($"Build {version} is not ready ({processing ?? "not listed"}).");
        await Task.Delay(TimeSpan.FromSeconds(30));
        signIn(); // a token lasts 15 minutes
    }
    var id = (string)build!["id"]!;
    Say($"Build {(string?)build["attributes"]?["version"]} is processed.");

    var external = (await GetAsync(http, $"/v1/betaGroups?filter[app]={app}&limit=200")).Where(g => (bool?)g["attributes"]?["isInternalGroup"] != true).ToList();
    if (external.Count == 0)
    {
        Say("There is no external group: nothing to do.");
        return 0;
    }

    var notes = Notes(version);
    var localizations = await GetAsync(http, $"/v1/builds/{id}/betaBuildLocalizations");
    Say($"What to Test: {notes.Length} characters, {localizations.Count} language(s) there.");
    if (!dryRun && notes.Length > 0)
    {
        foreach (var l in localizations)
            await SendAsync(http, HttpMethod.Patch, $"/v1/betaBuildLocalizations/{(string)l["id"]!}", Body("betaBuildLocalizations", (string)l["id"]!, new JsonObject { ["whatsNew"] = notes }));
        if (localizations.Count == 0)
            await SendAsync(http, HttpMethod.Post, "/v1/betaBuildLocalizations", Body("betaBuildLocalizations", null, new JsonObject { ["locale"] = "en-US", ["whatsNew"] = notes }, id));
    }

    Say($"Adding it to {external.Count} external group(s).");
    if (!dryRun) await AddToGroupsAsync(http, signIn, id, [.. external.Select(g => (string)g["id"]!)], Say);

    // Testers are told, and the build is handed out, by Apple itself once it is approved.
    var detail = await GetOneAsync(http, $"/v1/builds/{id}/buildBetaDetail");
    if (!dryRun && (bool?)detail["attributes"]?["autoNotifyEnabled"] != true)
        await SendAsync(http, HttpMethod.Patch, $"/v1/buildBetaDetails/{(string)detail["id"]!}", Body("buildBetaDetails", (string)detail["id"]!, new JsonObject { ["autoNotifyEnabled"] = true }));

    var state = (string?)detail["attributes"]?["externalBuildState"];
    if (state == "READY_FOR_BETA_SUBMISSION")
    {
        Say("Submitting it for TestFlight review.");
        if (!dryRun)
        {
            await SendAsync(http, HttpMethod.Post, "/v1/betaAppReviewSubmissions", Body("betaAppReviewSubmissions", null, null, id));
            state = (string?)(await GetOneAsync(http, $"/v1/builds/{id}/buildBetaDetail"))["attributes"]?["externalBuildState"];
        }
    }
    Say($"State for external testers: {state}.");
    if (!dryRun && state is ("MISSING_EXPORT_COMPLIANCE" or "PROCESSING_EXCEPTION" or "BETA_REJECTED" or "EXPIRED")) throw new Failure("Public testers do not get this build: see TestFlight in App Store Connect.");
    return 0;
}

// The release's section of RELEASE_NOTES.md as plain text; a build made again (1.0.1) has the notes of its release (1.0.0).
static string Notes(string version)
{
    var release = version[..version.LastIndexOf('.')] + ".";
    var lines = File.ReadLines("RELEASE_NOTES.md").SkipWhile(l => !l.StartsWith($"## v{release}", StringComparison.Ordinal)).Skip(1)
        .TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal));
    var text = string.Join('\n', lines).Replace("\n  ", " ").Replace("**", "").Replace("`", "").Trim();
    return text.Length <= 4000 ? text : text[..3999] + "…"; // Apple's limit
}

// A JSON:API body; `build` adds the relationship to a build.
static JsonObject Body(string type, string? id, JsonObject? attributes, string? build = null)
{
    var data = new JsonObject { ["type"] = type };
    if (id is not null) data["id"] = id;
    if (attributes is not null) data["attributes"] = attributes;
    if (build is not null) data["relationships"] = new JsonObject { ["build"] = new JsonObject { ["data"] = new JsonObject { ["type"] = "builds", ["id"] = build } } };
    return new JsonObject { ["data"] = data };
}

// The build to the groups. App Store Connect has answered 404 ("no resource of type 'builds'") here for a build it had just listed
// as processed (v1.4.0), and the run then stopped short of the public testers: a 404 is tried again for up to 15 minutes, each
// time also from the groups' side (the same link, made through POST /v1/betaGroups/{id}/relationships/builds).
static async Task AddToGroupsAsync(HttpClient http, Action signIn, string build, List<string> groups, Action<string> say)
{
    var until = DateTimeOffset.UtcNow.AddMinutes(15);
    for (var attempt = 1; ; attempt++)
    {
        var (status, text) = await TrySendAsync(http, HttpMethod.Post, $"/v1/builds/{build}/relationships/betaGroups", new JsonObject
        {
            ["data"] = new JsonArray([.. groups.Select(g => (JsonNode)new JsonObject { ["type"] = "betaGroups", ["id"] = g })]),
        });
        if (status is >= 200 and < 300) return;
        if (status == 404)
        {
            if (attempt == 1) await DiagnoseAsync(http, build, say);
            var added = 0;
            foreach (var group in groups)
            {
                var (groupStatus, groupText) = await TrySendAsync(http, HttpMethod.Post, $"/v1/betaGroups/{group}/relationships/builds", new JsonObject
                {
                    ["data"] = new JsonArray(new JsonObject { ["type"] = "builds", ["id"] = build }),
                });
                if (groupStatus is >= 200 and < 300) added++;
                else if (attempt == 1) say($"From the group's side: {groupStatus} {Detail(groupText)}");
            }
            if (added == groups.Count)
            {
                say("Added from the groups' side (the build's side answered 404).");
                return;
            }
        }
        var transient = status is 404 or 409 or 429 or >= 500 or 0;
        if (!transient || DateTimeOffset.UtcNow >= until)
            throw new Failure($"POST /v1/builds/{build}/relationships/betaGroups: {status} {text}");
        say($"App Store Connect answered {status} (attempt {attempt}); trying again in a minute.");
        await Task.Delay(TimeSpan.FromMinutes(1));
        signIn(); // a token lasts 15 minutes
    }
}

// What App Store Connect says about a build it refuses to link (for the public log: states and codes only, no names).
static async Task DiagnoseAsync(HttpClient http, string build, Action<string> say)
{
    foreach (var path in new[] { $"/v1/builds/{build}?fields[builds]=version,processingState,expired,usesNonExemptEncryption",
                                 $"/v1/builds/{build}/buildBetaDetail", $"/v1/builds/{build}/betaAppReviewSubmission" })
    {
        try
        {
            using var response = await http.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            var attributes = response.IsSuccessStatusCode ? JsonNode.Parse(text)?["data"]?["attributes"]?.ToJsonString() : Detail(text);
            say($"GET {path.Split('?')[0]}: {(int)response.StatusCode} {attributes}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { say($"GET {path.Split('?')[0]}: {e.Message}"); }
    }
}

static string Detail(string text)
{
    try { return (string?)JsonNode.Parse(text)?["errors"]?[0]?["detail"] ?? text; }
    catch (System.Text.Json.JsonException) { return text.Length > 300 ? text[..300] : text; }
}

/// <summary>The status (0: no answer) and body of a request that may fail.</summary>
static async Task<(int Status, string Text)> TrySendAsync(HttpClient http, HttpMethod method, string path, JsonObject body)
{
    try
    {
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return (0, e.Message); }
}

static async Task SendAsync(HttpClient http, HttpMethod method, string path, JsonObject body)
{
    using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    using var response = await http.SendAsync(request);
    if (!response.IsSuccessStatusCode) throw new Failure($"{method} {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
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
static async Task<List<JsonNode>> GetAsync(HttpClient http, string path) => [.. (await ReadAsync(http, path)).AsArray().Select(n => n!)];

static async Task<JsonNode> GetOneAsync(HttpClient http, string path) => await ReadAsync(http, path);

static async Task<JsonNode> ReadAsync(HttpClient http, string path)
{
    for (var attempt = 1; ; attempt++)
    {
        string problem;
        try
        {
            using var response = await http.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return JsonNode.Parse(text)!["data"]!;
            problem = $"{path.Split('?')[0]}: {(int)response.StatusCode} {text}";
            if ((int)response.StatusCode is >= 400 and < 500 and not 429) throw new Failure(problem);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { problem = $"{path.Split('?')[0]}: {e.Message}"; }
        if (attempt == 3) throw new Failure(problem);
        await Task.Delay(TimeSpan.FromSeconds(20 * attempt));
    }
}

internal sealed class Failure(string message) : Exception(message);
