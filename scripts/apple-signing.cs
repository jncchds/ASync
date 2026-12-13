// Sets up the signing of the iOS app for TestFlight with an App Store Connect API key (role Admin), on any system: checks what
// was made on Apple's website, creates the Apple Distribution certificate and the two App Store profiles, and stores them with
// the API key as the GitHub secrets .github/workflows/ios.yml reads (through `gh`, which must be signed in).
//
//   dotnet run scripts/apple-signing.cs -- --key .secrets/apple/AuthKey_XXXXXXXXXX.p8 --issuer <issuer id> --check
//   dotnet run scripts/apple-signing.cs -- --key .secrets/apple/AuthKey_XXXXXXXXXX.p8 --issuer <issuer id>
//
//   --check        only look; nothing is created or stored
//   --key-id ID    the key's id, when the file is not named AuthKey_<id>.p8
//   --repo O/R     the GitHub repository (default: the one of this folder)
//   --no-github    create the files but set no secrets
//
// Files go next to the key (keep them, never commit them): dist.p12 with dist.p12.password, app.mobileprovision,
// fileprovider.mobileprovision. Running it again uses the same certificate and makes new profiles (needed after a capability of
// an App ID changed); nothing in the Apple account is ever deleted. Keys and passwords are never printed.
#:property TargetFramework=net10.0
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

const string AppId = "ua.pp.chds.async", ExtensionId = AppId + ".fileprovider", Group = "group." + AppId;

string? Opt(string name) => Array.IndexOf(args, "--" + name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
var checkOnly = args.Contains("--check");
if (Opt("key") is not { } keyFile || Opt("issuer") is not { } issuer)
{
    Console.Error.WriteLine("usage: dotnet run scripts/apple-signing.cs -- --key AuthKey_<id>.p8 --issuer <issuer id> [--check] [--key-id ID] [--repo owner/name] [--no-github]");
    return 2;
}
try { return await RunAsync(); }
catch (Failure e)
{
    Console.Error.WriteLine($"✗ {e.Message}");
    return 1;
}

async Task<int> RunAsync()
{
    if (!File.Exists(keyFile)) throw new Failure($"{keyFile} does not exist.");
    var fileName = Path.GetFileNameWithoutExtension(keyFile);
    var keyId = Opt("key-id") ?? (fileName.StartsWith("AuthKey_", StringComparison.Ordinal) ? fileName["AuthKey_".Length..] : throw new Failure("The key's file is not named AuthKey_<id>.p8: add --key-id."));
    var directory = Path.GetDirectoryName(Path.GetFullPath(keyFile))!;
    var pem = File.ReadAllText(keyFile);
    using var key = ECDsa.Create();
    try { key.ImportFromPem(pem); }
    catch (Exception e) when (e is ArgumentException or CryptographicException) { throw new Failure($"{keyFile} is not a .p8 key: {e.Message}"); }

    using var http = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("ASYNC_APPLE_API") ?? "https://api.appstoreconnect.apple.com") };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(key, keyId, issuer));

    // ── What the website part made ──
    var problems = 0;
    void Check(bool ok, string good, string bad)
    {
        Console.WriteLine(ok ? $"✓ {good}" : $"✗ {bad}");
        if (!ok) problems++;
    }
    async Task<string?> AppIdAsync(string identifier, params string[] capabilities)
    {
        var all = await SendAsync(http, HttpMethod.Get, $"/v1/bundleIds?filter[identifier]={identifier}&limit=200");
        var id = (string?)Data(all).FirstOrDefault(b => (string?)b["attributes"]?["identifier"] == identifier)?["id"];
        Check(id is not null, $"App ID {identifier}", $"App ID {identifier} does not exist (Certificates, Identifiers & Profiles → Identifiers)");
        if (id is null) return null;
        var has = Data(await SendAsync(http, HttpMethod.Get, $"/v1/bundleIds/{id}/bundleIdCapabilities"))
            .Select(c => (string?)c["attributes"]?["capabilityType"]).ToHashSet();
        foreach (var c in capabilities) Check(has.Contains(c), $"  {c}", $"  {c} is not ticked for {identifier}");
        return id;
    }
    var app = await AppIdAsync(AppId, "APP_GROUPS", "PUSH_NOTIFICATIONS");
    var extension = await AppIdAsync(ExtensionId, "APP_GROUPS");
    var apps = Data(await SendAsync(http, HttpMethod.Get, $"/v1/apps?filter[bundleId]={AppId}"));
    var record = apps.FirstOrDefault(a => (string?)a["attributes"]?["bundleId"] == AppId);
    Check(record is not null, $"App Store Connect app \"{(string?)record?["attributes"]?["name"]}\"", $"App Store Connect has no app for {AppId} (Apps → + → New App)");
    var certificates = Data(await SendAsync(http, HttpMethod.Get, "/v1/certificates?limit=200")); // also shows that the key may manage them
    Console.WriteLine($"· {certificates.Count(c => (string?)c["attributes"]?["certificateType"] == "DISTRIBUTION")} Apple Distribution certificate(s) in the account");
    if (problems > 0) throw new Failure("Fix the lines marked ✗ on Apple's website first.");
    if (checkOnly)
    {
        Console.WriteLine("Ready. Whether the App IDs are in the app group shows in the profiles: run it without --check.");
        return 0;
    }

    // ── The certificate: the one from an earlier run, or a new one ──
    string P(string name) => Path.Combine(directory, name);
    string? certificateId = null;
    if (File.Exists(P("dist.p12")) && File.Exists(P("dist.p12.password")))
    {
        using var own = X509CertificateLoader.LoadPkcs12FromFile(P("dist.p12"), File.ReadAllText(P("dist.p12.password")));
        certificateId = (string?)certificates.FirstOrDefault(c => (string?)c["attributes"]?["certificateContent"] is { } content
            && Convert.FromBase64String(content).AsSpan().SequenceEqual(own.RawData))?["id"];
        if (certificateId is null || own.NotAfter < DateTime.Now.AddDays(7)) throw new Failure($"{P("dist.p12")} is expired or revoked: move it away and run this again for a new certificate.");
        Console.WriteLine($"✓ Certificate of an earlier run, valid until {own.NotAfter:yyyy-MM-dd}");
    }
    else
    {
        using var rsa = RSA.Create(2048);
        var csr = new CertificateRequest("CN=ASync distribution", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
        var created = (await SendAsync(http, HttpMethod.Post, "/v1/certificates", Body("certificates", new JsonObject { ["certificateType"] = "DISTRIBUTION", ["csrContent"] = csr })))["data"]!;
        certificateId = (string)created["id"]!;
        using var issued = X509CertificateLoader.LoadCertificate(Convert.FromBase64String((string)created["attributes"]!["certificateContent"]!));
        using var withKey = issued.CopyWithPrivateKey(rsa);
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        // TripleDES/SHA-1: what macOS's `security import` reads for certain.
        Private(P("dist.p12.password"), Encoding.ASCII.GetBytes(password));
        Private(P("dist.p12"), withKey.ExportPkcs12(Pkcs12ExportPbeParameters.Pkcs12TripleDesSha1, password));
        Console.WriteLine($"✓ New certificate {issued.GetNameInfo(X509NameType.SimpleName, false)}, valid until {issued.NotAfter:yyyy-MM-dd}");
    }

    // ── The profiles ──
    async Task ProfileAsync(string file, string label, string bundle, params string[] needs)
    {
        var body = Body("profiles", new JsonObject { ["name"] = $"ASync {label} {DateTime.UtcNow:yyyy-MM-dd HHmmss}", ["profileType"] = "IOS_APP_STORE" });
        body["data"]!["relationships"] = new JsonObject
        {
            ["bundleId"] = new JsonObject { ["data"] = new JsonObject { ["type"] = "bundleIds", ["id"] = bundle } },
            ["certificates"] = new JsonObject { ["data"] = new JsonArray(new JsonObject { ["type"] = "certificates", ["id"] = certificateId }) },
        };
        var profile = (await SendAsync(http, HttpMethod.Post, "/v1/profiles", body))["data"]!["attributes"]!;
        var bytes = Convert.FromBase64String((string)profile["profileContent"]!);
        // A signed envelope around a plist in clear text: what it allows can be searched for.
        var text = Encoding.Latin1.GetString(bytes);
        foreach (var need in needs)
            if (!text.Contains($"<string>{need}</string>", StringComparison.Ordinal) && !text.Contains($"<key>{need}</key>", StringComparison.Ordinal))
                throw new Failure(need == Group
                    ? $"The App ID for \"{label}\" is not in the app group {Group}: Identifiers → the App ID → App Groups → Configure, select it, Save; then run this again."
                    : $"The profile for \"{label}\" lacks {need}: tick the capability for its App ID and run this again.");
        Private(P(file), bytes);
        Console.WriteLine($"✓ Profile {(string?)profile["name"]}: {string.Join(", ", needs)}");
    }
    await ProfileAsync("app.mobileprovision", "App", app!, Group, "aps-environment");
    await ProfileAsync("fileprovider.mobileprovision", "File Provider", extension!, Group);
    Console.WriteLine($"  Files in {directory}: keep them safe, never commit them.");
    if (args.Contains("--no-github")) return 0;

    // ── GitHub ──
    string B64(string file) => Convert.ToBase64String(File.ReadAllBytes(P(file)));
    foreach (var (name, value) in new[]
    {
        ("IOS_DISTRIBUTION_P12", B64("dist.p12")), ("IOS_DISTRIBUTION_P12_PASSWORD", File.ReadAllText(P("dist.p12.password"))),
        ("IOS_PROVISIONING_PROFILE", B64("app.mobileprovision")), ("IOS_FILEPROVIDER_PROVISIONING_PROFILE", B64("fileprovider.mobileprovision")),
        ("APPSTORE_API_KEY_ID", keyId), ("APPSTORE_API_ISSUER_ID", issuer), ("APPSTORE_API_KEY_P8", pem),
    })
    {
        await SecretAsync(name, value);
        Console.WriteLine($"✓ GitHub secret {name}");
    }
    Console.WriteLine("Done: the next run of ios.yml signs the app; a version tag uploads it to TestFlight.");
    return 0;
}

async Task SecretAsync(string name, string value)
{
    var start = new ProcessStartInfo("gh") { RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var a in (string[])["secret", "set", name, .. Opt("repo") is { } repo ? (string[])["--repo", repo] : []]) start.ArgumentList.Add(a);
    Process process;
    try { process = Process.Start(start)!; }
    catch (System.ComponentModel.Win32Exception) { throw new Failure("The GitHub CLI (gh) is not installed. The files are made: install it, `gh auth login`, and run this again."); }
    using (process)
    {
        await process.StandardInput.WriteAsync(value); // not on the command line, where other programs could read it
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new Failure($"gh secret set {name}: {error.Trim()}");
    }
}

static string Token(ECDsa key, string keyId, string issuer)
{
    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static byte[] Json(JsonObject o) => Encoding.UTF8.GetBytes(o.ToJsonString());
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var signed = B64(Json(new JsonObject { ["alg"] = "ES256", ["kid"] = keyId, ["typ"] = "JWT" })) + "." +
                 B64(Json(new JsonObject { ["iss"] = issuer, ["iat"] = now - 60, ["exp"] = now + 900, ["aud"] = "appstoreconnect-v1" }));
    return $"{signed}.{B64(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256))}";
}

static JsonObject Body(string type, JsonObject attributes) => new() { ["data"] = new JsonObject { ["type"] = type, ["attributes"] = attributes } };

static List<JsonNode> Data(JsonNode response) => [.. response["data"]!.AsArray().Select(n => n!)];

static async Task<JsonNode> SendAsync(HttpClient http, HttpMethod method, string path, JsonObject? body = null)
{
    using var request = new HttpRequestMessage(method, path);
    if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    using var response = await http.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    if (response.IsSuccessStatusCode) return JsonNode.Parse(text)!;
    string? detail = null;
    try { detail = string.Join(" ", JsonNode.Parse(text)?["errors"]?.AsArray().Select(e => (string?)e?["detail"] ?? (string?)e?["title"]) ?? []); }
    catch (System.Text.Json.JsonException) { /* not Apple's JSON */ }
    throw new Failure($"{method} {path.Split('?')[0]}: {(int)response.StatusCode} {detail}" + (int)response.StatusCode switch
    {
        401 => "\n  Apple does not accept the key: check the Issuer ID, the key's id and this computer's clock. An APNs key does not work here.",
        403 => "\n  The key may not do this: it needs the Admin role (Users and Access → Integrations → Team Keys), and any new Apple agreement must be accepted.",
        409 when path.Contains("certificates") => "\n  Apple allows only a few distribution certificates: revoke one that is not used any more, or use its .p12.",
        _ => "",
    });
}

static void Private(string path, byte[] content)
{
    if (File.Exists(path)) File.Delete(path);
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using var file = new FileStream(path, options);
    file.Write(content);
}

internal sealed class Failure(string message) : Exception(message);
