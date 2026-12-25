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

// zlib native compatibility
foreach (var (name, window) in new[] { ("raw", -15), ("wrapped", 15), ("gzip", 31) }) {
    byte[] input = File.ReadAllBytes(Fixture("zlib_" + name + ".bin"));
    byte[] expected = File.ReadAllBytes(Fixture("zlib_" + name + ".expected"));
    byte[] actual = NativeCodecs.ZlibDeflateWindow(input, window);
    Check(actual.SequenceEqual(expected), "zlib " + name);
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
    File.WriteAllText(Path.Combine(planRoot, "config", "sodium-options.json"), "{\"local\":true}\n");
    File.WriteAllText(Path.Combine(planRoot, "options.txt"), "key_forward:key.keyboard.w\notherOption:0\n");
    File.WriteAllText(Path.Combine(planRoot, "saves", "World", "level.dat"), "OLDWORLD");
    File.WriteAllText(Path.Combine(planRoot, "resourcepacks", "extra.zip"), "EXTRA");
    File.WriteAllText(Path.Combine(planRoot, "PCL.ini"), "local pcl");
    File.WriteAllText(Path.Combine(planRoot, "TestInstance.json"), "{\"local\":true}");
    using UpdatePackage package = UpdatePackage.OpenLocal(Fixture("eapack_plan.zip"));
    UpdatePolicySet policies = UpdatePlanner.CreateDefaultPolicies(package);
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
}
finally { Clean(planRoot); }

// HTTP Range: only needed byte ranges are fetched, and servers without Range fall back to a verified full download.
{
    byte[] remoteBytes = File.ReadAllBytes(Fixture("eapack_v2.zip"));
    string remoteSha1 = UpdateHashing.ComputeHash(remoteBytes, "sha1");
    using TestHttpServer server = new();
    server.AddRoute("/range", remoteBytes, true);
    server.AddRoute("/full", remoteBytes, false);
    server.AddRoute("/tampered-range", remoteBytes.Select((b, i) => i == 600 ? (byte)(b ^ 0x40) : b).ToArray(), true);

    using (UpdatePackage remote = UpdatePackage.OpenRemote(new[] { server.BaseUrl + "/range" }, remoteSha1, remoteBytes.Length)) {
        Check(remote.HasSignature, "remote signature detected");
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
        var warnings = UpdateApplier.Recover(badJournalRoot);
        Check(!File.Exists(Path.Combine(badJournalRoot, ".pcl-update", "manifest.json")), "recover rejects external manifest path");
        Check(warnings.Count > 0, "recover reports invalid journal");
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
        Check(!File.Exists(Path.Combine(rollbackRoot, "blocked", "child.txt")), "apply failure left no added file");
        Check(!File.Exists(Path.Combine(rollbackRoot, "a.txt.pcl_new")), "apply failure cleaned temporary file");
        Check(!Directory.Exists(Path.Combine(rollbackRoot, ".pcl-update", "work")), "apply failure cleaned work dir");
    } finally { Clean(rollbackRoot); }
}

// Path safety and target set validation.
foreach (string badPath in new[] { "../evil.txt", "/abs/evil.txt", "C:/abs.txt", "mods/../evil.txt", "mods/evil.txt:ads", "CON.txt", "mods/trailing.", "mods/trailing " }) {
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


// CurseForge maps use a small cache group and extract safely into saves.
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
    } finally { Clean(mapRoot); }

    string extractRoot = NewRoot();
    try {
        string archive = Path.Combine(extractRoot, "map.pclmap");
        using (FileStream fs = File.Create(archive))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) {
            WriteZipEntry(zip, "MyWorld/level.dat", "LEVEL");
            WriteZipEntry(zip, "MyWorld/region/r.0.0.mca", "REGION");
        }
        string saves = Path.Combine(extractRoot, "saves");
        MapArchives.ExtractToDirectory(archive, saves);
        Check(File.ReadAllText(Path.Combine(saves, "MyWorld", "level.dat")) == "LEVEL", "map archive extracts world file");
        Check(File.ReadAllText(Path.Combine(saves, "MyWorld", "region", "r.0.0.mca")) == "REGION", "map archive extracts nested file");

        string evilArchive = Path.Combine(extractRoot, "evil.pclmap");
        using (FileStream fs = File.Create(evilArchive))
        using (ZipArchive zip = new(fs, ZipArchiveMode.Create)) WriteZipEntry(zip, "../evil.txt", "EVIL");
        bool evilRejected = false;
        try { MapArchives.ExtractToDirectory(evilArchive, saves); } catch { evilRejected = true; }
        Check(evilRejected, "map archive path traversal rejected");
        Check(!File.Exists(Path.Combine(extractRoot, "evil.txt")), "map archive traversal wrote nothing");
    } finally { Clean(extractRoot); }
}

Console.WriteLine($"ALL PASSED {passed}");
