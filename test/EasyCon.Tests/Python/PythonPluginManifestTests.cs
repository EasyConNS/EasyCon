#nullable enable
using EasyCon.Python.Plugins;

namespace EasyCon.Tests.Python;

[TestFixture]
public sealed class PythonPluginManifestTests
{
    private string _dir = "";

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ezcon-py-plugin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string WritePlugin(string folder, string manifestToml, string initBody = "def register():\n    pass\n")
    {
        string dir = Path.Combine(_dir, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "__init__.py"), initBody);
        File.WriteAllText(Path.Combine(dir, PythonPluginManifest.ManifestFileName), manifestToml);
        return dir;
    }

    [Test]
    public void Load_ParsesFieldsPermissionsAndDependencies()
    {
        string dir = WritePlugin("demo", """
            # 插件示例注释
            id = "demo_plug"
            version = "2.1.0"
            api_version = "1.0"
            entry = "__init__.py"
            permissions = ["console", "timers"]
            dependencies = ["base_plug", "other"]

            [permissions]
            vision = true
            """);

        PythonPluginManifest manifest = PythonPluginManifest.Load(dir);
        Assert.Multiple(() =>
        {
            Assert.That(manifest.Id, Is.EqualTo("demo_plug"));
            Assert.That(manifest.Version, Is.EqualTo("2.1.0"));
            Assert.That(manifest.ApiVersion, Is.EqualTo("1.0"));
            Assert.That(manifest.Permissions, Is.EquivalentTo(["console", "timers", "vision"]));
            Assert.That(manifest.Dependencies, Is.EqualTo(["base_plug", "other"]));
            Assert.That(Path.GetFullPath(manifest.EntryPath), Is.EqualTo(Path.Combine(dir, "__init__.py")));
        });
    }

    [Test]
    public void Load_RejectsUnsupportedApiVersion()
    {
        string dir = WritePlugin("badver", "id = \"badver\"\napi_version = \"99\"\n");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => PythonPluginManifest.Load(dir))!;
        Assert.That(ex.Message, Does.Contain("api_version"));
    }

    [Test]
    public void Load_RejectsEntryEscapingPluginDirectory()
    {
        string dir = WritePlugin("escape", "id = \"escape\"\nentry = \"../outside.py\"\n");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => PythonPluginManifest.Load(dir))!;
        Assert.That(ex.Message, Does.Contain("之外"));
    }

    [Test]
    public void Load_RejectsMissingManifestAndMissingEntry()
    {
        string empty = Path.Combine(_dir, "empty");
        Directory.CreateDirectory(empty);
        Assert.Throws<FileNotFoundException>(() => PythonPluginManifest.Load(empty));

        string noEntry = Path.Combine(_dir, "noentry");
        Directory.CreateDirectory(noEntry);
        File.WriteAllText(Path.Combine(noEntry, PythonPluginManifest.ManifestFileName), "id = \"noentry\"\nentry = \"missing.py\"\n");
        Assert.Throws<FileNotFoundException>(() => PythonPluginManifest.Load(noEntry));
    }

    [Test]
    public void Discover_FindsOnlyValidPluginDirectoriesSorted()
    {
        WritePlugin("b_dir", "id = \"b_plug\"\n");
        WritePlugin("a_dir", "id = \"a_plug\"\n");
        Directory.CreateDirectory(Path.Combine(_dir, "not_a_plugin"));
        File.WriteAllText(Path.Combine(_dir, "stray.toml"), "id = \"x\"\n");

        IReadOnlyList<string> found = PythonPluginHost.Discover(_dir);
        Assert.That(found.Count, Is.EqualTo(2));
        Assert.That(PythonPluginManifest.Load(found[0]).Id, Is.EqualTo("a_plug"));
        Assert.That(PythonPluginManifest.Load(found[1]).Id, Is.EqualTo("b_plug"));
        Assert.That(PythonPluginHost.Discover(null), Is.Empty);
        Assert.That(PythonPluginHost.Discover(Path.Combine(_dir, "does_not_exist")), Is.Empty);
    }

    [Test]
    public void Load_SupportsInlineCommentsAndSingleQuotes()
    {
        string dir = WritePlugin("keys", "id = \"UP\"  # comment with \"quotes\"\nversion = '3.0'\n");
        PythonPluginManifest manifest = PythonPluginManifest.Load(dir);
        Assert.That(manifest.Id, Is.EqualTo("UP"));
        Assert.That(manifest.Version, Is.EqualTo("3.0"));
    }
}