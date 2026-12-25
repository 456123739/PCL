using System.IO.Compression;
using System.Text;
using IncrementalUpdate.Tests;
using PCLCS.IncrementalUpdate;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
string fixtures = args.Length > 0 ? args[0] : Path.Combine(Directory.GetCurrentDirectory(), "tests", "IncrementalUpdate", "fixtures");
NativeCodecs.Configure(
    Environment.GetEnvironmentVariable("PCL_ZSTD_LIB") ?? "/tmp/libzstd/usr/lib/x86_64-linux-gnu/libzstd.so.1",
    Environment.GetEnvironmentVariable("PCL_ZLIB_LIB") ?? "/usr/lib/x86_64-linux-gnu/libz.so.1");

int passed = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAILED: " + name); passed++; Console.WriteLine("ok " + name); }
string H(string s) => UpdateHashing.ComputeHash(Encoding.UTF8.GetBytes(s), "sha1");
string Fixture(string name) => Path.Combine(fixtures, name);

// BLAKE2b vectors
Check(UpdateHashing.Hex(Blake2b128.Compute(Array.Empty<byte>())) == "cae66941d9efbd404e4d88758ea67670", "blake2b empty");
Check(UpdateHashing.Hex(Blake2b128.Compute(Encoding.UTF8.GetBytes("AAA"))) == "cd412d3cbcbec6c25a825f8d8c33ec62", "blake2b AAA");
Check(H("") == "da39a3ee5e6b4b0d3255bfef95601890afd80709", "sha1 empty");
foreach (var (length, expected) in new[] {
    (127, "2e1c55f3b67cd9bec47c0bc6fc7f22f4"), (128, "9a1656851f7c741c8758868e53e82acb"),
    (129, "c47902f20a439ade21136a7f4f1d4cca"), (255, "0ed23e599174fb08c19b99c6cdb325df"),
    (256, "b786bd29617274d8a015f30499a98553"), (257, "f02e1d4a9576b94496ac2503d66e38df"),
    (300, "10a337673c5b01f206a5c2395161960e"), (1024, "1e2627260ae965563c86287d76d66a5c"),
    (1048576, "47e40875a7b6de495faac61e35fc56d2")
}) {
    byte[] data = new byte[length];
    for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 17 + 3) % 256);
    Check(UpdateHashing.Hex(Blake2b128.Compute(data)) == expected, "blake2b vector " + length);
}
// Streaming must produce the same hash as one-shot.
{
    byte[] data = new byte[1048576];
    for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 17 + 3) % 256);
    using Blake2b128 streamHasher = new();
    for (int offset = 0; offset < data.Length; offset += 7777) streamHasher.Update(data, offset, Math.Min(7777, data.Length - offset));
    Check(UpdateHashing.Hex(streamHasher.Finish()) == "47e40875a7b6de495faac61e35fc56d2", "blake2b streaming split blocks");
}

// zlib native compatibility
foreach (var (name, window) in new[] { ("raw", -15), ("wrapped", 15), ("gzip", 31) }) {
    byte[] input = File.ReadAllBytes(Fixture("zlib_" + name + ".bin"));
    byte[] expected = File.ReadAllBytes(Fixture("zlib_" + name + ".expected"));
    byte[] actual = NativeCodecs.ZlibDeflateWindow(input, window);
    // gzip 头第 9 字节是生成系统标记（Linux=3、Windows=10）；压缩算法与载荷必须逐字节一致。
    if (window == 31 && expected.Length > 10 && actual.Length == expected.Length) expected[9] = actual[9];
    if (!actual.SequenceEqual(expected))
        throw new Exception($"FAILED: zlib {name}，actual={Convert.ToHexString(actual)}，expected={Convert.ToHexString(expected)}");
    Check(true, "zlib " + name);
}

// canonical signature vectors from Easier
var settings = Newtonsoft.Json.Linq.JObject.Parse("{\"format_version\":1,\"recommended_strategies\":{\"mods\":\"完全匹配\"},\"nested\":{\"z\":1,\"a\":true}}");
var manifest = Newtonsoft.Json.Linq.JObject.Parse("{\"format_version\":1,\"pack_name\":\"演示\",\"pack_version\":\"1.2.3\",\"signature_version\":2}");
var entries = new List<(string, long, string)> { ("ea_settings.json", 3, H("AAA")), ("overrides/", 0, H("")), ("overrides/mods/a.jar", 3, H("BBB")) };
string payload = CanonicalJson.SignaturePayload(settings, manifest, entries, true);
string sig = UpdateHashing.ComputeHash(Encoding.UTF8.GetBytes(payload), "sha256");
Console.WriteLine(payload);
Check(sig == "eaccf7684ec3d1edba757d616d6713810e6201c7796ee9f38366b214803c8eb6", "signature v2 vector");
var entriesNoDir = entries.Where(e => !e.Item1.EndsWith("/")).ToList();
string sig2 = UpdateHashing.ComputeHash(Encoding.UTF8.GetBytes(CanonicalJson.SignaturePayload(settings, manifest, entriesNoDir, true)), "sha256");
Check(sig2 == "a0b0f9a71ba9b14546ee4446001c7ebfadaced576814fb73c36e6d2c590b00d5", "signature v2 EAPK2 vector");


string NewRoot() { string p = Path.Combine(Path.GetTempPath(), "pcl-update-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(p); return p; }
void Clean(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { } }
void WriteZipEntry(ZipArchive zip, string name, string text) {
    ZipArchiveEntry entry = zip.CreateEntry(name);
    using Stream stream = entry.Open();
    byte[] bytes = Encoding.UTF8.GetBytes(text);
    stream.Write(bytes, 0, bytes.Length);
}

// ZIP v2/v1, tamper and EAPK2 signature/transform tests
foreach (string file in new[] { "eapack_v2.zip", "eapack_v1.zip", "eapk2.eapack" }) {
    string root = NewRoot();
    try {
        using UpdatePackage package = UpdatePackage.OpenLocal(Fixture(file));
        Check(package.HasSignature, file + " detected signature");
        UpdatePolicySet policies = UpdatePlanner.CreateDefaultPolicies(package);
        UpdatePlan plan = UpdatePlanner.Build(package, root, "TestInstance", policies);
        Check(plan.CanApply && plan.Entries.Any(e => e.RelativePath == "mods/a.jar"), file + " plan has jar");
        UpdateStager.VerifyAndStage(package, plan);
        Check(package.SignatureVerified == true, file + " signature verified");
        Check(File.Exists(Path.Combine(plan.StageDirectory, "mods", "a.jar")), file + " staged jar");
        if (file == "eapk2.eapack") {
            Check(File.ReadAllBytes(Path.Combine(plan.StageDirectory, "mods", "a.jar")).SequenceEqual(File.ReadAllBytes(Fixture("sample.jar"))), "eapk2 jar restored");
            Check(File.ReadAllBytes(Path.Combine(plan.StageDirectory, "saves", "World", "region", "r.0.0.mca")).SequenceEqual(File.ReadAllBytes(Fixture("sample.mca"))), "eapk2 mca restored");
        }
    } finally { Clean(root); }
}

string tamperRoot = NewRoot();
try {
    using UpdatePackage bad = UpdatePackage.OpenLocal(Fixture("eapack_tampered.zip"));
    UpdatePlan badPlan = UpdatePlanner.Build(bad, tamperRoot, "TestInstance");
    bool failed = false;
    try { UpdateStager.VerifyAndStage(bad, badPlan); } catch (InvalidDataException) { failed = true; }
    Check(failed, "tampered signature rejected");
    Check(bad.SignatureVerified == false, "tampered signature state false");
} finally { Clean(tamperRoot); }

// v1 content tampering that keeps the central-directory CRC must be detected by re-reading content.
string v1ContentRoot = NewRoot();
try {
    using UpdatePackage badV1Content = UpdatePackage.OpenLocal(Fixture("eapack_v1_content_tampered.zip"));
    UpdatePlan badV1Plan = UpdatePlanner.Build(badV1Content, v1ContentRoot, "TestInstance");
    bool failed = false;
    try { UpdateStager.VerifyAndStage(badV1Content, badV1Plan); } catch (InvalidDataException) { failed = true; }
    Check(failed, "v1 content tampering with unchanged CRC rejected");
    Check(badV1Content.SignatureVerified == false, "v1 content tampering marks signature false");
} finally { Clean(v1ContentRoot); }

// MRPACK: local same-hash file is not queued for download; missing/changed files are.
string mrRoot = NewRoot();
try {
    Directory.CreateDirectory(Path.Combine(mrRoot, "mods"));
    File.WriteAllBytes(Path.Combine(mrRoot, "mods", "a.jar"), Encoding.UTF8.GetBytes("NEWA"));
    using UpdatePackage mr = UpdatePackage.OpenLocal(Fixture("mrpack.mrpack"));
    UpdatePlan mrPlan = UpdatePlanner.Build(mr, mrRoot, "TestInstance");
    Check(mrPlan.Entries.Any(e => e.RelativePath == "mods/a.jar" && e.Change == UpdateChange.Unchanged), "mrpack unchanged file skipped");
    Check(mrPlan.Entries.Any(e => e.RelativePath == "config/test.toml" && e.Change == UpdateChange.Add), "mrpack override add");
    Check(mrPlan.Entries.Any(e => e.RelativePath == "mods/b.jar" && e.Change == UpdateChange.Add), "mrpack override add second");
    Check(mrPlan.DownloadBytes == 0, "mrpack no download for unchanged index file");
    File.WriteAllBytes(Path.Combine(mrRoot, "mods", "a.jar"), Encoding.UTF8.GetBytes("OLDA"));
    UpdatePlan mrPlan2 = UpdatePlanner.Build(mr, mrRoot, "TestInstance");
    Check(mrPlan2.Entries.Any(e => e.RelativePath == "mods/a.jar" && e.Change == UpdateChange.Modify), "mrpack changed index file queued");
    Check(mrPlan2.DownloadBytes == 4, "mrpack changed download size");
} finally { Clean(mrRoot); }

// CurseForge manifest resolver
string cfRoot = NewRoot();
try {
    using UpdatePackage cf = UpdatePackage.OpenLocal(Fixture("cf.zip"), refs => refs.Select(r => new CurseForgeResolvedFile {
        ProjectId = r.ProjectId, FileId = r.FileId, FileName = "cfmod.jar", TargetPath = "mods/cfmod.jar",
        Sha1 = UpdateHashing.ComputeHash(Encoding.UTF8.GetBytes("CF"), "sha1"), Size = 2,
        DownloadUrls = new List<string> { "https://example.invalid/cfmod.jar" }, Required = r.Required
    }).ToList());
    UpdatePlan cfPlan = UpdatePlanner.Build(cf, cfRoot, "TestInstance");
    Check(cfPlan.Entries.Any(e => e.RelativePath == "mods/cfmod.jar" && e.Target.Source == UpdateSourceKind.Download), "cf file resolved");
} finally { Clean(cfRoot); }

// End-to-end planner + applier with PCL instance layout.
string planRoot = NewRoot();
try {
    Directory.CreateDirectory(Path.Combine(planRoot, "mods"));
    Directory.CreateDirectory(Path.Combine(planRoot, "config"));
    Directory.CreateDirectory(Path.Combine(planRoot, "saves", "World"));
    Directory.CreateDirectory(Path.Combine(planRoot, "resourcepacks"));
    File.WriteAllText(Path.Combine(planRoot, "mods", "a.jar"), "OLD");
    File.WriteAllText(Path.Combine(planRoot, "mods", "old.jar"), "OLDEXTRA");
    File.WriteAllText(Path.Combine(planRoot, "mods", "user.jar"), "USER");
    File.WriteAllText(Path.Combine(planRoot, "config", "test.toml"), "value = 0\n");
    File.WriteAllText(Path.Combine(planRoot, "config", "test.toml.pcl_new"), "USER_OWNED_TEMP_NAME");
    File.WriteAllText(Path.Combine(planRoot, "config", "sodium-options.json"), "{\"local\":true}\n");
    File.WriteAllText(Path.Combine(planRoot, "options.txt"), "key_forward:key.keyboard.w\notherOption:0\n");
    File.WriteAllText(Path.Combine(planRoot, "saves", "World", "level.dat"), "OLDWORLD");
    File.WriteAllText(Path.Combine(planRoot, "resourcepacks", "extra.zip"), "EXTRA");
    File.WriteAllText(Path.Combine(planRoot, "PCL.ini"), "local pcl");
    File.WriteAllText(Path.Combine(planRoot, "TestInstance.json"), "{\"local\":true}");
    using UpdatePackage package = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
    UpdatePolicySet policies = UpdatePlanner.CreateDefaultPolicies(package);
    UpdatePlan safePlan = UpdatePlanner.Build(package, planRoot, "TestInstance", policies);
    Check(!safePlan.Entries.Any(e => e.Change == UpdateChange.Delete), "first update without manifest preserves local extras by default");
    Check(File.Exists(Path.Combine(planRoot, "mods", "user.jar")), "safe first plan writes nothing");
    policies.AllowInitialDelete = true;
    UpdatePlan plan = UpdatePlanner.Build(package, planRoot, "TestInstance", policies);
    Check(plan.Errors.Count == 0, "plan no errors");
    Check(plan.Entries.Any(e => e.RelativePath == "mods/new.jar" && e.Change == UpdateChange.Add), "plan new jar add");
    Check(plan.Entries.Any(e => e.RelativePath == "mods/a.jar" && e.Change == UpdateChange.Modify), "plan a jar modify");
    Check(plan.Entries.Any(e => e.RelativePath == "mods/old.jar" && e.Change == UpdateChange.Delete), "plan old jar delete");
    Check(plan.Entries.Any(e => e.RelativePath == "mods/user.jar" && e.Change == UpdateChange.Delete), "plan first-update extra jar delete");
    Check(plan.Entries.Any(e => e.RelativePath == "config/sodium-options.json" && e.Change == UpdateChange.Skip), "plan smart exclude config");
    Check(plan.Entries.Any(e => e.RelativePath == "saves/World/level.dat" && e.Change == UpdateChange.Skip), "plan skip save");
    Check(plan.Entries.Any(e => e.RelativePath == "options.txt" && e.Change == UpdateChange.Modify && e.Strategy == UpdateStrategy.MergeKeys), "plan merge keys");
    Check(plan.Entries.Any(e => e.RelativePath == "PCL.ini" && e.Change == UpdateChange.Skip), "plan protected PCL.ini");
    Check(plan.Entries.Any(e => e.RelativePath == "TestInstance.json" && e.Change == UpdateChange.Skip), "plan protected instance json");
    Check(plan.Entries.Any(e => e.RelativePath == "resourcepacks/extra.zip" && e.Change == UpdateChange.Delete), "plan extra resourcepack delete");
    UpdateStager.VerifyAndStage(package, plan);
    ApplyReport report = UpdateApplier.Apply(plan);
    Check(report.Added > 0 && report.Modified > 0 && report.Deleted > 0, "apply report counts");
    Check(File.ReadAllText(Path.Combine(planRoot, "mods", "a.jar")) == File.ReadAllText(Fixture("sample.jar")), "apply a jar replaced");
    Check(File.ReadAllText(Path.Combine(planRoot, "mods", "new.jar")) == "NEWMOD", "apply new jar added");
    Check(!File.Exists(Path.Combine(planRoot, "mods", "old.jar")), "apply old jar removed");
    Check(!File.Exists(Path.Combine(planRoot, "mods", "user.jar")), "apply first-update user jar removed");
    Check(File.ReadAllText(Path.Combine(planRoot, "config", "test.toml")) == "value = 1\n", "apply config updated");
    Check(File.ReadAllText(Path.Combine(planRoot, "config", "test.toml.pcl_new")) == "USER_OWNED_TEMP_NAME", "apply preserves unrelated fixed-temp-named user file");
    Check(File.ReadAllText(Path.Combine(planRoot, "config", "sodium-options.json")) == "{\"local\":true}\n", "apply smart exclude preserved");
    Check(File.ReadAllText(Path.Combine(planRoot, "options.txt")).Contains("key_forward:key.keyboard.w"), "apply merge keys preserved");
    Check(File.ReadAllText(Path.Combine(planRoot, "options.txt")).Contains("newOption:1"), "apply merge keys new content");
    Check(!File.ReadAllText(Path.Combine(planRoot, "options.txt")).Contains("otherOption"), "apply merge keys discards other local lines");
    Check(File.ReadAllText(Path.Combine(planRoot, "saves", "World", "level.dat")) == "OLDWORLD", "apply save preserved");
    Check(File.ReadAllText(Path.Combine(planRoot, "PCL.ini")) == "local pcl", "apply PCL.ini preserved");
    Check(File.ReadAllText(Path.Combine(planRoot, "TestInstance.json")) == "{\"local\":true}", "apply instance json preserved");
    Check(!File.Exists(Path.Combine(planRoot, "resourcepacks", "extra.zip")), "apply extra resourcepack removed");
    Check(File.Exists(Path.Combine(planRoot, "resourcepacks", "rp.zip")), "apply resourcepack added");
    Check(File.Exists(Path.Combine(planRoot, ".pcl-update", "manifest.json")), "manifest written");
    Check(!Directory.Exists(Path.Combine(planRoot, ".pcl-update", "work")), "work dir cleaned");
    Check(!Directory.Exists(plan.StageDirectory), "stage cleaned");
    // Second update: user-added mod must survive when a previous manifest exists.
    File.WriteAllText(Path.Combine(planRoot, "mods", "user2.jar"), "USER2");
    UpdatePlan plan2 = UpdatePlanner.Build(package, planRoot, "TestInstance", policies);
    Check(plan2.HasPreviousManifest, "plan2 has previous manifest");
    Check(plan2.Entries.All(e => !(e.Change == UpdateChange.Delete && e.RelativePath == "mods/user2.jar")), "plan2 preserves unmanaged user jar");
    Check(plan2.Entries.Any(e => e.RelativePath == "options.txt" && e.Change == UpdateChange.Unchanged && !e.NeedsSource), "already merged options.txt is unchanged on next plan");
}
finally { Clean(planRoot); }

// HTTP Range: only needed byte ranges are fetched, and servers without Range fall back to a verified full download.
{
    byte[] remoteBytes = File.ReadAllBytes(Fixture("eapack_v2.zip"));
    string remoteSha1 = UpdateHashing.ComputeHash(remoteBytes, "sha1");
    using TestHttpServer server = new();
    server.AddRoute("/range", remoteBytes, true);
    server.AddRoute("/full", remoteBytes, false);
    server.AddRoute("/bad-full", remoteBytes.Select((b, i) => i == 600 ? (byte)(b ^ 0x40) : b).ToArray(), false);
    server.AddRoute("/good-full", remoteBytes, false);
    server.AddRoute("/flaky-range", remoteBytes, true, true);
    server.AddRoute("/tampered-range", remoteBytes.Select((b, i) => i == 600 ? (byte)(b ^ 0x40) : b).ToArray(), true);

    using (UpdatePackage remote = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/range" }, remoteSha1, remoteBytes.Length)) {
        Check(remote.HasSignature, "remote signature detected");
        Check(remote.Info.UsedRangeReads && !remote.Info.PackageHashVerified, "remote range integrity state is explicit");
        Check(server.FullRequests == 0 && server.RangeRequests > 0, "remote package read through ranges only");
        string remoteRoot = NewRoot();
        try {
            UpdatePlan remotePlan = UpdatePlanner.Build(remote, remoteRoot, "RemoteInstance");
            UpdateStager.VerifyAndStage(remote, remotePlan);
            Check(remote.SignatureVerified == true, "remote signature verified");
            Check(File.Exists(Path.Combine(remotePlan.StageDirectory, "mods", "a.jar")), "remote jar staged");
        } finally { Clean(remoteRoot); }
    }

    using (UpdatePackage fallback = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/missing", server.BaseUrl + "/full" }, remoteSha1, remoteBytes.Length)) {
        Check(fallback.Info.Warnings.Any(w => w.Contains("不支持分段")), "remote full download fallback");
        Check(!fallback.Info.UsedRangeReads && fallback.Info.PackageHashVerified, "full fallback integrity state is explicit");
    }

    using (UpdatePackage mirrorFallback = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/bad-full", server.BaseUrl + "/good-full" }, remoteSha1, remoteBytes.Length)) {
        Check(mirrorFallback.Info.PackageHashVerified && mirrorFallback.HasSignature, "full fallback tries the next mirror after hash failure");
    }

    using (UpdatePackage mixedFallback = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/flaky-range", server.BaseUrl + "/full" }, remoteSha1, remoteBytes.Length)) {
        Check(mixedFallback.HasSignature && mixedFallback.Info.PackageHashVerified && !mixedFallback.Info.UsedRangeReads,
            "failed Range source falls back to a verified full-download mirror");
    }

    foreach (string algorithm in new[] { "md5", "sha256", "sha512" }) {
        string fullHash = UpdateHashing.ComputeHash(remoteBytes, algorithm);
        using UpdatePackage hashedFallback = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/full" }, fullHash, remoteBytes.Length);
        Check(hashedFallback.Info.PackageHashVerified, algorithm + " full package fallback verifies package hash");
    }

    bool badFullRejected = false;
    try {
        using UpdatePackage bad = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/full" }, new string('0', 40), remoteBytes.Length);
    } catch { badFullRejected = true; }
    Check(badFullRejected, "remote full download hash rejected");

    bool badRangeSignatureRejected = false;
    string badRoot = NewRoot();
    try {
        using UpdatePackage bad = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/tampered-range" }, remoteSha1, remoteBytes.Length);
        UpdatePlan badPlan = UpdatePlanner.Build(bad, badRoot, "TamperedRemote");
        try { UpdateStager.VerifyAndStage(bad, badPlan); } catch { badRangeSignatureRejected = true; }
    } finally { Clean(badRoot); }
    Check(badRangeSignatureRejected, "remote tampered signed package rejected");
}

// Crash recovery: installing journals roll back targets, installed journals finish the manifest commit.
{
    string recoverRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(recoverRoot, "mods"));
        File.WriteAllText(Path.Combine(recoverRoot, "mods", "a.jar"), "OLD_A");
        File.WriteAllText(Path.Combine(recoverRoot, "mods", "delete.jar"), "OLD_DEL");
        string work = Path.Combine(recoverRoot, ".pcl-update", "work", "crash-session");
        Directory.CreateDirectory(Path.Combine(work, "backup", "mods"));
        File.WriteAllText(Path.Combine(work, "backup", "mods", "a.jar"), "OLD_A");
        File.WriteAllText(Path.Combine(work, "backup", "mods", "delete.jar"), "OLD_DEL");
        File.WriteAllText(Path.Combine(recoverRoot, "mods", "a.jar"), "NEW_A");
        File.WriteAllText(Path.Combine(recoverRoot, "mods", "new.jar"), "NEW_ADD");
        File.Delete(Path.Combine(recoverRoot, "mods", "delete.jar"));
        string journal = Newtonsoft.Json.JsonConvert.SerializeObject(new {
            Session = "crash-session", InstanceRoot = recoverRoot, Phase = "installing",
            StageDirectory = Path.Combine(recoverRoot, ".pcl-update", "stage", "crash-session"),
            ManifestTemp = Path.Combine(work, "manifest.json"),
            Operations = new object[] {
                new { RelativePath = "mods/a.jar", Kind = "Modify", OriginalExisted = true, State = "Installed", BackupRelative = "backup/mods/a.jar" },
                new { RelativePath = "mods/new.jar", Kind = "Add", OriginalExisted = false, State = "Installed", BackupRelative = "" },
                new { RelativePath = "mods/delete.jar", Kind = "Delete", OriginalExisted = true, State = "Deleted", BackupRelative = "backup/mods/delete.jar" }
            }
        });
        File.WriteAllText(Path.Combine(work, "journal.json"), journal);
        var warnings = UpdateApplier.Recover(recoverRoot);
        Check(File.ReadAllText(Path.Combine(recoverRoot, "mods", "a.jar")) == "OLD_A", "recover restore modified");
        Check(!File.Exists(Path.Combine(recoverRoot, "mods", "new.jar")), "recover remove added");
        Check(File.ReadAllText(Path.Combine(recoverRoot, "mods", "delete.jar")) == "OLD_DEL", "recover restore deleted");
        Check(!Directory.Exists(work), "recover clean work dir");
        Check(warnings.Count > 0, "recover reports rollback warning");
    } finally { Clean(recoverRoot); }

    string installedRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(installedRoot, "mods"));
        File.WriteAllText(Path.Combine(installedRoot, "mods", "a.jar"), "NEW_A");
        string work = Path.Combine(installedRoot, ".pcl-update", "work", "installed-session");
        Directory.CreateDirectory(work);
        string manifestTemp = Path.Combine(work, "manifest.json");
        File.WriteAllText(manifestTemp, "{\"schema\":\"1\",\"files\":{\"mods/a.jar\":{\"sha1\":\"0000000000000000000000000000000000000000\",\"size\":5}}}");
        string journal = Newtonsoft.Json.JsonConvert.SerializeObject(new {
            Session = "installed-session", InstanceRoot = installedRoot, Phase = "installed",
            StageDirectory = Path.Combine(installedRoot, ".pcl-update", "stage", "installed-session"),
            ManifestTemp = manifestTemp,
            Operations = new object[] { new { RelativePath = "mods/a.jar", Kind = "Modify", OriginalExisted = true, State = "Installed", BackupRelative = "backup/mods/a.jar" } }
        });
        File.WriteAllText(Path.Combine(work, "journal.json"), journal);
        var warnings = UpdateApplier.Recover(installedRoot);
        Check(File.Exists(Path.Combine(installedRoot, ".pcl-update", "manifest.json")), "recover commits installed manifest");
        Check(!Directory.Exists(work), "recover cleans committed work");
        Check(warnings.Count > 0, "recover reports forward commit warning");
    } finally { Clean(installedRoot); }

    string badJournalRoot = NewRoot();
    try {
        string work = Path.Combine(badJournalRoot, ".pcl-update", "work", "evil");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(badJournalRoot, "outside.json"), "OUTSIDE");
        string journal = Newtonsoft.Json.JsonConvert.SerializeObject(new {
            Session = "evil", InstanceRoot = badJournalRoot, Phase = "installed",
            StageDirectory = Path.Combine(badJournalRoot, ".pcl-update", "stage", "evil"),
            ManifestTemp = Path.Combine(badJournalRoot, "outside.json"),
            Operations = new object[0]
        });
        File.WriteAllText(Path.Combine(work, "journal.json"), journal);
        bool invalidJournalRejected = false;
        try { UpdateApplier.Recover(badJournalRoot); } catch (InvalidOperationException) { invalidJournalRejected = true; }
        Check(invalidJournalRejected, "recover rejects invalid journal and blocks");
        Check(!File.Exists(Path.Combine(badJournalRoot, ".pcl-update", "manifest.json")), "recover rejects external manifest path");

        string cleanRoot = NewRoot();
        try {
            using UpdatePackage pkg = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
            UpdatePlan safePlan = UpdatePlanner.Build(pkg, cleanRoot, "TestInstance");
            safePlan.InstanceRoot = badJournalRoot;
            bool applyBlocked = false;
            try { UpdateApplier.Apply(safePlan); } catch (InvalidOperationException) { applyBlocked = true; }
            Check(applyBlocked, "apply refuses to continue when old journal recovery failed");
        } finally { Clean(cleanRoot); }
    } finally { Clean(badJournalRoot); }
}


// Missing required CurseForge metadata blocks the plan instead of silently updating an incomplete pack.
{
    string cfMissingRoot = NewRoot();
    try {
        using UpdatePackage cfMissing = UpdatePackage.OpenLocal(Fixture("cf.zip"), refs => Array.Empty<CurseForgeResolvedFile>());
        UpdatePlan missingPlan = UpdatePlanner.Build(cfMissing, cfMissingRoot, "TestInstance");
        Check(missingPlan.Errors.Any(e => e.Contains("CurseForge")), "missing required CurseForge file blocks apply");
        Check(!missingPlan.CanApply, "blocked plan cannot apply");
    } finally { Clean(cfMissingRoot); }
}


// Mid-apply failure must roll back earlier replacements instead of leaving a half-updated instance.
{
    string rollbackRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(rollbackRoot, "mods"));
        File.WriteAllText(Path.Combine(rollbackRoot, "a.txt"), "OLD");
        File.WriteAllText(Path.Combine(rollbackRoot, "a.txt.pcl_new"), "USER_TEMP_SURVIVES_ROLLBACK");
        File.WriteAllText(Path.Combine(rollbackRoot, "blocked"), "I am a file");
        string stage = Path.Combine(rollbackRoot, ".pcl-update", "stage", "rollback");
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, "a.txt"), "NEW_A");
        Directory.CreateDirectory(Path.Combine(stage, "blocked"));
        File.WriteAllText(Path.Combine(stage, "blocked", "child.txt"), "NEW_B");
        PlanEntry Make(string rel, string content, UpdateChange change) => new() {
            RelativePath = rel, Change = change, NeedsSource = true, Strategy = UpdateStrategy.FullMatch,
            ExpectedAlgorithm = "sha1", ExpectedHash = H(content), ExpectedSize = Encoding.UTF8.GetByteCount(content),
            Target = new PackageFile { RelativePath = rel, Source = UpdateSourceKind.Package }
        };
        UpdatePlan plan = new() {
            InstanceRoot = rollbackRoot, InstanceName = "TestInstance", PlanId = "rollback", StageDirectory = stage,
            Entries = new List<PlanEntry> { Make("a.txt", "NEW_A", UpdateChange.Modify), Make("blocked/child.txt", "NEW_B", UpdateChange.Add) }
        };
        plan.PlanId = "rollback";
        bool failed = false;
        try { UpdateApplier.Apply(plan); } catch (InvalidOperationException) { failed = true; }
        Check(failed, "apply failure thrown");
        Check(File.ReadAllText(Path.Combine(rollbackRoot, "a.txt")) == "OLD", "apply failure rolled back replaced file");
        Check(File.ReadAllText(Path.Combine(rollbackRoot, "a.txt.pcl_new")) == "USER_TEMP_SURVIVES_ROLLBACK", "rollback preserves unrelated fixed-temp-named user file");
        Check(!File.Exists(Path.Combine(rollbackRoot, "blocked", "child.txt")), "apply failure left no added file");
        Check(!Directory.EnumerateFiles(rollbackRoot, ".pcl_new-*", SearchOption.AllDirectories).Any(), "apply failure cleaned owned temporary files");
        Check(!Directory.Exists(Path.Combine(rollbackRoot, ".pcl-update", "work")), "apply failure cleaned work dir");
    } finally { Clean(rollbackRoot); }
}

// Path safety and target set validation.
foreach (string badPath in new[] { "../evil.txt", "/abs/evil.txt", "C:/abs.txt", "mods/../evil.txt", "mods/evil.txt:ads", "CON.txt", "mods/COM¹.jar", "mods/LPT³.txt", "CONIN$.txt", "CONOUT$.txt", "CLOCK$.txt", "mods/trailing.", "mods/trailing " }) {
    bool rejected = false;
    try { PathSafety.NormalizeRelative(badPath); } catch { rejected = true; }
    Check(rejected, "reject path " + badPath);
}
Check(PathSafety.NormalizeRelative("mods/ok.jar") == "mods/ok.jar", "normalize valid path");
{
    bool rejected = false;
    try { PathSafety.ValidateTargetSet(new[] { "mods/a.jar", "MODS/A.JAR" }); } catch { rejected = true; }
    Check(rejected, "reject case-insensitive duplicate target");
}
{
    bool rejected = false;
    try { PathSafety.ValidateTargetSet(new[] { "mods/a", "mods/a/b.txt" }); } catch { rejected = true; }
    Check(rejected, "reject file-directory target conflict");
}
{
    bool rejected = false;
    try { PathSafety.CombineWithin(Path.GetTempPath(), "../outside"); } catch { rejected = true; }
    Check(rejected, "reject path escaping instance root");
}


// CurseForge maps use a small cache group and are extracted into saves inside the same transaction.
{
    string mapRoot = NewRoot();
    try {
        byte[] mapBytes = Encoding.UTF8.GetBytes("MAPZIP");
        using UpdatePackage cfMap = UpdatePackage.OpenLocal(Fixture("cf.zip"), refs => refs.Select(r => new CurseForgeResolvedFile {
            ProjectId = r.ProjectId, FileId = r.FileId, FileName = "MyMap.zip", TargetPath = ".pclmaps/MyMap.zip.pclmap",
            Sha1 = UpdateHashing.ComputeHash(mapBytes, "sha1"), Size = mapBytes.Length,
            DownloadUrls = new List<string> { "https://example.invalid/MyMap.zip" }, Required = r.Required, MapArchive = true
        }).ToList());
        UpdatePlan mapPlan = UpdatePlanner.Build(cfMap, mapRoot, "TestInstance");
        Check(mapPlan.Entries.Any(e => e.RelativePath == ".pclmaps/MyMap.zip.pclmap" && e.Target.MapArchive && e.Strategy == UpdateStrategy.ReplaceSame), "map archive uses replace-same cache group");
        Check(mapPlan.Policies.Groups[".pclmaps"].Strategy == UpdateStrategy.ReplaceSame, "map cache default policy");
        Check(mapPlan.Policies.Groups.ContainsKey("saves") && mapPlan.Policies.Groups["saves"].Strategy == UpdateStrategy.SkipSame, "map archive exposes saves policy with skip-same default");
        Check(mapPlan.Warnings.Any(w => w.Contains("地图压缩包") && w.Contains("存档策略")), "map archive plan discloses extraction and policy");
        Directory.CreateDirectory(Path.Combine(mapRoot, "saves", "MyWorld"));
        File.WriteAllText(Path.Combine(mapRoot, "saves", "MyWorld", "level.dat"), "PLANNED_WORLD");
        UpdatePolicySet overwriteMapPolicies = UpdatePlanner.CreateDefaultPolicies(cfMap);
        overwriteMapPolicies.Groups["saves"].Strategy = UpdateStrategy.ReplaceSame;
        UpdatePlan overwriteMapPlan = UpdatePlanner.Build(cfMap, mapRoot, "TestInstance", overwriteMapPolicies);
        Check(overwriteMapPlan.MapLocalSha1.ContainsKey("saves/MyWorld/level.dat"), "map overwrite plan captures saves SHA1 snapshot");
    } finally { Clean(mapRoot); }

    string extractRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(extractRoot, "saves", "MyWorld"));
        File.WriteAllText(Path.Combine(extractRoot, "saves", "MyWorld", "level.dat"), "OLDLEVEL");
        string stage = Path.Combine(extractRoot, ".pcl-update", "stage", "map-test");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "map.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) {
            WriteZipEntry(zip, "MyWorld/level.dat", "NEWLEVEL");
            WriteZipEntry(zip, "MyWorld/region/r.0.0.mca", "NEWREGION");
        }
        string archiveHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1");
        PlanEntry mapCache = new() {
            RelativePath = ".pclmaps/map.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = archiveHash, ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/map.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan mapApply = new() {
            InstanceRoot = extractRoot, InstanceName = "TestInstance", PlanId = "map-test", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            MapLocalSha1 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["saves/MyWorld/level.dat"] = H("OLDLEVEL") },
            Entries = new List<PlanEntry> { mapCache }
        };
        UpdateApplier.Apply(mapApply);
        Check(File.ReadAllText(Path.Combine(extractRoot, "saves", "MyWorld", "level.dat")) == "NEWLEVEL", "map archive transaction extracts and replaces world file");
        Check(File.ReadAllText(Path.Combine(extractRoot, "saves", "MyWorld", "region", "r.0.0.mca")) == "NEWREGION", "map archive transaction extracts nested file");
        Check(File.Exists(Path.Combine(extractRoot, ".pclmaps", "map.pclmap")), "map cache kept for later content comparison");
        Check(!Directory.Exists(stage), "map archive stage cleaned after commit");
        Check(File.Exists(Path.Combine(extractRoot, ".pcl-update", "manifest.json")), "map cache is recorded in manifest");
    } finally { Clean(extractRoot); }

    string evilRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(evilRoot, "saves"));
        string stage = Path.Combine(evilRoot, ".pcl-update", "stage", "map-evil");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "evil.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) WriteZipEntry(zip, "../evil.txt", "EVIL");
        PlanEntry evilCache = new() {
            RelativePath = ".pclmaps/evil.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/evil.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan evilPlan = new() { InstanceRoot = evilRoot, InstanceName = "TestInstance", PlanId = "map-evil", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            Entries = new List<PlanEntry> { evilCache } };
        bool rejected = false;
        try { UpdateApplier.Apply(evilPlan); } catch (Exception) { rejected = true; }
        Check(rejected, "map archive path traversal rejected before applying");
        Check(!File.Exists(Path.Combine(evilRoot, "evil.txt")), "map archive traversal wrote nothing");
        Check(!File.Exists(Path.Combine(evilRoot, ".pclmaps", "evil.pclmap")), "map archive transaction rolled back cache on conflict");
    } finally { Clean(evilRoot); }
}

// Files previously managed by this feature are removed when a package drops the whole top-level group.
{
    string removedGroupRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(removedGroupRoot, "mods"));
        Directory.CreateDirectory(Path.Combine(removedGroupRoot, ".pcl-update"));
        File.WriteAllText(Path.Combine(removedGroupRoot, "mods", "old.jar"), "OLD");
        AppliedManifest previous = new() { Files = { ["mods/old.jar"] = new AppliedManifestFile { Sha1 = H("OLD"), Size = 3 } } };
        File.WriteAllText(Path.Combine(removedGroupRoot, ".pcl-update", "manifest.json"), Newtonsoft.Json.JsonConvert.SerializeObject(previous));
        byte[] dummy = Encoding.UTF8.GetBytes("RP");
        using UpdatePackage cfWithoutMods = UpdatePackage.OpenLocal(Fixture("cf.zip"), refs => refs.Select(r => new CurseForgeResolvedFile {
            ProjectId = r.ProjectId, FileId = r.FileId, FileName = "pack.zip", TargetPath = "resourcepacks/pack.zip",
            Sha1 = UpdateHashing.ComputeHash(dummy, "sha1"), Size = dummy.Length,
            DownloadUrls = new List<string> { "https://example.invalid/pack.zip" }, Required = r.Required
        }).ToList());
        UpdatePlan removedPlan = UpdatePlanner.Build(cfWithoutMods, removedGroupRoot, "TestInstance");
        Check(removedPlan.Entries.Any(e => e.RelativePath == "mods/old.jar" && e.Change == UpdateChange.Delete), "managed files in removed top-level group are deleted");
    } finally { Clean(removedGroupRoot); }
}

// Opt-in first delete must not delete unmanaged files on the next run once a manifest exists.
{
    string baselineRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(baselineRoot, "mods"));
        File.WriteAllText(Path.Combine(baselineRoot, "mods", "user.jar"), "USER");
        using UpdatePackage baselinePackage = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
        UpdatePolicySet baselinePolicies = UpdatePlanner.CreateDefaultPolicies(baselinePackage);
        UpdatePlan baselinePlan = UpdatePlanner.Build(baselinePackage, baselineRoot, "TestInstance", baselinePolicies);
        Check(!baselinePlan.Entries.Any(e => e.RelativePath == "mods/user.jar" && e.Change == UpdateChange.Delete), "default first plan keeps user jar");
        UpdateStager.VerifyAndStage(baselinePackage, baselinePlan);
        UpdateApplier.Apply(baselinePlan);
        Check(File.Exists(Path.Combine(baselineRoot, "mods", "user.jar")), "default first apply keeps user jar");
        File.WriteAllText(Path.Combine(baselineRoot, "mods", "later.jar"), "LATER");
        UpdatePlan baselinePlan2 = UpdatePlanner.Build(baselinePackage, baselineRoot, "TestInstance", baselinePolicies);
        Check(!baselinePlan2.Entries.Any(e => e.RelativePath == "mods/later.jar" && e.Change == UpdateChange.Delete), "later plan keeps unmanaged jar");
    } finally { Clean(baselineRoot); }
}


// A map archive that lies about entry sizes must fail during extraction and roll back.
{
    string lieMapRoot = NewRoot();
    try {
        string stage = Path.Combine(lieMapRoot, ".pcl-update", "stage", "map-lie");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "evil.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        File.Copy(Fixture("zip_size_lie.zip"), archiveCache);
        PlanEntry cacheEntry = new() {
            RelativePath = ".pclmaps/evil.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/evil.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan lieMapPlan = new() {
            InstanceRoot = lieMapRoot, InstanceName = "TestInstance", PlanId = "map-lie", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            Entries = new List<PlanEntry> { cacheEntry }
        };
        bool failed = false;
        try { UpdateApplier.Apply(lieMapPlan); } catch (Exception) { failed = true; }
        Check(failed, "map archive size lie is rejected");
        Check(!File.Exists(Path.Combine(lieMapRoot, "saves", "mods", "evil.bin")), "map archive size lie writes no save file");
        Check(!File.Exists(Path.Combine(lieMapRoot, ".pclmaps", "evil.pclmap")), "map archive size lie rolls back cache");
        Check(!Directory.Exists(Path.Combine(lieMapRoot, ".pcl-update", "work")), "map archive size lie cleans work directory");
    } finally { Clean(lieMapRoot); }
}

// Files in a disabled policy group are not recorded as managed, so later package changes cannot delete user files.
{
    string disabledRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(disabledRoot, "mods"));
        File.WriteAllText(Path.Combine(disabledRoot, "mods", "a.jar"), "USERJAR");
        using UpdatePackage pkg = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
        UpdatePolicySet pol = UpdatePlanner.CreateDefaultPolicies(pkg);
        pol.Groups["mods"].Enabled = false;
        UpdatePlan plan = UpdatePlanner.Build(pkg, disabledRoot, "TestInstance", pol);
        Check(plan.Entries.Any(e => e.RelativePath == "mods/a.jar" && e.Change == UpdateChange.Skip && !e.IncludeInManifest), "disabled group file is unmanaged");
        UpdateStager.VerifyAndStage(pkg, plan);
        UpdateApplier.Apply(plan);
        string manifestJson = File.ReadAllText(Path.Combine(disabledRoot, ".pcl-update", "manifest.json"));
        var managedManifest = Newtonsoft.Json.Linq.JObject.Parse(manifestJson);
        var files = managedManifest["Files"] as Newtonsoft.Json.Linq.JObject;
        Check(files != null && files["mods/a.jar"] == null, "disabled group file is not recorded in manifest");
        Check(File.ReadAllText(Path.Combine(disabledRoot, "mods", "a.jar")) == "USERJAR", "disabled group file remains untouched");
    } finally { Clean(disabledRoot); }
}

// Declared ZIP sizes are enforced while streaming, not only after reading the whole entry.
{
    using FileRandomAccessSource source = new(Fixture("zip_size_lie.zip"));
    using ZipPackageReader zip = new(source, ownsSource: false);
    Check(zip.Entries.Count == 1 && zip.Entries[0].LogicalSize == 10, "size-lie fixture exposes declared small size");
    bool rejected = false;
    try { zip.ReadAll(zip.Entries[0]); } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "ZIP entry exceeding declared size is rejected during read");
}

// EAPK2 block raw sizes are capped absolutely and relative to the whole container, regardless of fake entry sizes.
{
    using FileRandomAccessSource source = new(Fixture("eapk2_block_bomb.eapack"));
    bool rejected = false;
    try { using Eapk2PackageReader bomb = new(source, ownsSource: false); } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "EAPK2 block table raw-size bomb is rejected");
}
{
    using FileRandomAccessSource source = new(Fixture("eapk2_inflate_budget.eapack"));
    bool rejected = false;
    try { using Eapk2PackageReader bomb = new(source, ownsSource: false); } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "EAPK2 unused entries cannot inflate block raw budget");
}
{
    using FileRandomAccessSource source = new(Fixture("eapk2_chunk_replay.eapack"));
    using Eapk2PackageReader replay = new(source, ownsSource: false);
    replay.ResetDecompressionBudget();
    bool rejected = false;
    try {
        using Stream input = replay.OpenLogical(replay.Entries[0]);
        input.CopyTo(Stream.Null);
    } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "EAPK2 alternating repeated blocks cannot bypass runtime decompression budget");
}

// EAPK2 has no CRC32 semantics: signed content can omit per-entry SHA1, unsigned content must fail closed.
{
    string signedRoot = NewRoot();
    try {
        using UpdatePackage signed = UpdatePackage.OpenLocal(Fixture("eapk2_missing_sha1_signed.eapack"));
        UpdatePlan plan = UpdatePlanner.Build(signed, signedRoot, "TestInstance");
        Check(plan.Entries.Where(e => e.NeedsSource).All(e => e.ExpectedAlgorithm != "crc32" && string.IsNullOrEmpty(e.ExpectedHash)), "EAPK2 missing SHA1 never falls back to fake CRC32");
        Check(plan.CanApply, "signed EAPK2 without entry SHA1 remains usable");
        UpdateStager.VerifyAndStage(signed, plan);
        Check(signed.SignatureVerified == true, "EAPK2 v2 signature verifies content without entry SHA1");
    } finally { Clean(signedRoot); }

    string unsignedRoot = NewRoot();
    try {
        using UpdatePackage unsigned = UpdatePackage.OpenLocal(Fixture("eapk2_missing_sha1_unsigned.eapack"));
        UpdatePlan plan = UpdatePlanner.Build(unsigned, unsignedRoot, "TestInstance");
        Check(!plan.CanApply && plan.Errors.Any(e => e.Contains("缺少 SHA1")), "unsigned EAPK2 without entry SHA1 is blocked");
    } finally { Clean(unsignedRoot); }
}

// Map archives follow the saves policy; default skip-same preserves existing worlds, and the map switch can disable extraction.
{
    string mapPolicyRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(mapPolicyRoot, "saves", "MyWorld"));
        File.WriteAllText(Path.Combine(mapPolicyRoot, "saves", "MyWorld", "level.dat"), "LOCALWORLD");
        string stage = Path.Combine(mapPolicyRoot, ".pcl-update", "stage", "map-policy");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "map.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) WriteZipEntry(zip, "MyWorld/level.dat", "ARCHIVEWORLD");
        PlanEntry cacheEntry = new() {
            RelativePath = ".pclmaps/map.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/map.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan skipPlan = new() {
            InstanceRoot = mapPolicyRoot, InstanceName = "TestInstance", PlanId = "map-policy", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.SkipSame } } },
            Entries = new List<PlanEntry> { cacheEntry }
        };
        ApplyReport skipReport = UpdateApplier.Apply(skipPlan);
        Check(File.ReadAllText(Path.Combine(mapPolicyRoot, "saves", "MyWorld", "level.dat")) == "LOCALWORLD", "saves skip-same keeps existing map file");
        Check(skipReport.MapSkipped > 0 && skipReport.MapExtracted == 0, "saves skip-same reports skipped map files");
        Check(File.Exists(Path.Combine(mapPolicyRoot, ".pclmaps", "map.pclmap")), "saves skip-same still installs map cache");
    } finally { Clean(mapPolicyRoot); }

    string disabledMapRoot = NewRoot();
    try {
        string stage = Path.Combine(disabledMapRoot, ".pcl-update", "stage", "map-disabled");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "map.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) WriteZipEntry(zip, "World/level.dat", "NEVER");
        PlanEntry cacheEntry = new() {
            RelativePath = ".pclmaps/map.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/map.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan offPlan = new() {
            InstanceRoot = disabledMapRoot, InstanceName = "TestInstance", PlanId = "map-disabled", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = false, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            Entries = new List<PlanEntry> { cacheEntry }
        };
        ApplyReport offReport = UpdateApplier.Apply(offPlan);
        Check(!File.Exists(Path.Combine(disabledMapRoot, "saves", "World", "level.dat")), "disabled map extraction writes no saves files");
        Check(offReport.MapExtracted == 0, "disabled map extraction reports no map files");
    } finally { Clean(disabledMapRoot); }
}

// Each plan gets a unique stage directory, so two sessions cannot delete each other's staged files.
{
    string stageRoot = NewRoot();
    try {
        using UpdatePackage pkg = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
        UpdatePlan first = UpdatePlanner.Build(pkg, stageRoot, "TestInstance");
        UpdatePlan second = UpdatePlanner.Build(pkg, stageRoot, "TestInstance");
        Check(!string.Equals(first.StageDirectory, second.StageDirectory, StringComparison.OrdinalIgnoreCase), "plans use unique stage directories");
        Check(first.StageDirectory.StartsWith(Path.Combine(stageRoot, ".pcl-update", "stage"), StringComparison.OrdinalIgnoreCase), "unique stage stays in update directory");
    } finally { Clean(stageRoot); }
}

// Local edits after planning abort before any write, and process lock blocks re-entrant Apply.
{
    string staleRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(staleRoot, "mods"));
        File.WriteAllText(Path.Combine(staleRoot, "mods", "a.jar"), "OLD");
        using UpdatePackage pkg = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
        UpdatePolicySet pol = UpdatePlanner.CreateDefaultPolicies(pkg);
        UpdatePlan p = UpdatePlanner.Build(pkg, staleRoot, "TestInstance", pol);
        UpdateStager.VerifyAndStage(pkg, p);
        File.WriteAllText(Path.Combine(staleRoot, "mods", "a.jar"), "CHANGED_AFTER_PLAN");
        bool rejected = false;
        try { UpdateApplier.Apply(p); } catch (Exception) { rejected = true; }
        Check(rejected, "local edit after planning rejects apply");
        Check(File.ReadAllText(Path.Combine(staleRoot, "mods", "a.jar")) == "CHANGED_AFTER_PLAN", "local edit after planning is not overwritten");
    } finally { Clean(staleRoot); }

    string lockRoot = NewRoot();
    try {
        Directory.CreateDirectory(lockRoot);
        using (UpdateProcessLock.Acquire(lockRoot)) {
            bool blocked = false;
            try { using (UpdateProcessLock.Acquire(lockRoot)) { } } catch (Exception) { blocked = true; }
            Check(blocked, "second update process lock is rejected");
        }
        using (UpdateProcessLock.Acquire(lockRoot)) { }
        Check(true, "update process lock reacquires after release");
    } finally { Clean(lockRoot); }
}

// A failing map extraction rolls back both extracted world files and the map cache.
{
    string rollbackMapRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(rollbackMapRoot, "saves", "World"));
        File.WriteAllText(Path.Combine(rollbackMapRoot, "saves", "World", "level.dat"), "OLDLEVEL");
        File.WriteAllText(Path.Combine(rollbackMapRoot, "saves", "blocked"), "FILE_BLOCK");
        string stage = Path.Combine(rollbackMapRoot, ".pcl-update", "stage", "map-rollback");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "map.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) {
            WriteZipEntry(zip, "World/level.dat", "NEWLEVEL");
            WriteZipEntry(zip, "blocked/child.txt", "WILLFAIL");
        }
        PlanEntry cacheEntry = new() {
            RelativePath = ".pclmaps/map.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/map.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan rollbackMapPlan = new() { InstanceRoot = rollbackMapRoot, InstanceName = "TestInstance", PlanId = "map-rollback", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            MapLocalSha1 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["saves/World/level.dat"] = H("OLDLEVEL") },
            Entries = new List<PlanEntry> { cacheEntry } };
        bool failed = false;
        try { UpdateApplier.Apply(rollbackMapPlan); } catch (Exception) { failed = true; }
        Check(failed, "map extraction failure is reported");
        Check(File.ReadAllText(Path.Combine(rollbackMapRoot, "saves", "World", "level.dat")) == "OLDLEVEL", "map extraction failure restores existing save");
        Check(!File.Exists(Path.Combine(rollbackMapRoot, "saves", "blocked", "child.txt")), "map extraction failure leaves no added save file");
        Check(!File.Exists(Path.Combine(rollbackMapRoot, ".pclmaps", "map.pclmap")), "map extraction failure rolls back installed cache");
        Check(File.ReadAllText(Path.Combine(rollbackMapRoot, "saves", "blocked")) == "FILE_BLOCK", "map extraction failure leaves blocking file untouched");
    } finally { Clean(rollbackMapRoot); }
}

// Existing map files use the plan-time snapshot, so edits made after analysis are never silently overwritten.
{
    string staleMapRoot = NewRoot();
    try {
        Directory.CreateDirectory(Path.Combine(staleMapRoot, "saves", "World"));
        File.WriteAllText(Path.Combine(staleMapRoot, "saves", "World", "level.dat"), "PLANNED");
        string stage = Path.Combine(staleMapRoot, ".pcl-update", "stage", "map-stale");
        Directory.CreateDirectory(stage);
        string archiveCache = Path.Combine(stage, ".pclmaps", "map.pclmap");
        Directory.CreateDirectory(Path.GetDirectoryName(archiveCache));
        using (FileStream fs = File.Create(archiveCache))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) WriteZipEntry(zip, "World/level.dat", "ARCHIVE");
        PlanEntry cacheEntry = new() {
            RelativePath = ".pclmaps/map.pclmap", Change = UpdateChange.Add, NeedsSource = true,
            ExpectedAlgorithm = "sha1", ExpectedHash = UpdateHashing.ComputeFileHash(archiveCache, "sha1"), ExpectedSize = new FileInfo(archiveCache).Length,
            Target = new PackageFile { RelativePath = ".pclmaps/map.pclmap", Source = UpdateSourceKind.Package, MapArchive = true }
        };
        UpdatePlan staleMapPlan = new() {
            InstanceRoot = staleMapRoot, InstanceName = "TestInstance", PlanId = "map-stale", StageDirectory = stage,
            Policies = new UpdatePolicySet { MapExtract = true, Groups = new Dictionary<string, PolicyGroup> { ["saves"] = new PolicyGroup { Key = "saves", Enabled = true, Strategy = UpdateStrategy.ReplaceSame } } },
            MapLocalSha1 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["saves/World/level.dat"] = H("PLANNED") },
            Entries = new List<PlanEntry> { cacheEntry }
        };
        File.WriteAllText(Path.Combine(staleMapRoot, "saves", "World", "level.dat"), "EDITED_AFTER_PLAN");
        bool rejected = false;
        try { UpdateApplier.Apply(staleMapPlan); } catch (IOException) { rejected = true; }
        Check(rejected, "map overwrite rejects local edit made after planning");
        Check(File.ReadAllText(Path.Combine(staleMapRoot, "saves", "World", "level.dat")) == "EDITED_AFTER_PLAN", "map overwrite preserves post-plan local edit");
        Check(!File.Exists(Path.Combine(staleMapRoot, ".pclmaps", "map.pclmap")), "stale map overwrite writes no cache");
    } finally { Clean(staleMapRoot); }
}

Console.WriteLine($"ALL PASSED {passed}");
