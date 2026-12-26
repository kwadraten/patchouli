using System.Diagnostics;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.Host.Composition;

namespace Patchouli.Tests;

public sealed class AlphaPackagingTests
{
    [Fact]
    public async Task AppImage_launcher_restarts_inside_the_same_bundle_without_replaying_activation()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string root = Directory.CreateTempSubdirectory("Patchouli AppDir ").FullName;
        try
        {
            string launcher = Path.Combine(root, "AppRun");
            File.Copy(TestPaths.FromRepositoryRoot("packaging", "linux", "assets", "AppRun"), launcher);
            string bin = Directory.CreateDirectory(Path.Combine(root, "usr", "bin")).FullName;
            string desktop = Path.Combine(bin, "Patchouli.UI");
            File.WriteAllText(desktop, $$"""
                                         #!/bin/sh
                                         echo "$@"
                                         if [ -f started ]; then exit 12; fi
                                         touch started
                                         exit {{UI.Program.RestartExitCode}}
                                         """);
            File.SetUnixFileMode(desktop, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            ProcessStartInfo start = new("/bin/sh")
            {
                WorkingDirectory = root,
                ArgumentList = { launcher, "--open-uri", "patchouli://library" },
                RedirectStandardOutput = true
            };
            using Process process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            process.ExitCode.Should().Be(12);
            (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Should().Equal("--restart-via-launcher --open-uri patchouli://library", "--restart-via-launcher");
        }
        finally
        {
            TestTempFileCleanup.DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void BuildInfo_exposes_version()
    {
        BuildInfo.AppName.Should().Be("Patchouli.NET");
        BuildInfo.Version.Should().Be("0.4.3");
        BuildInfo.SchemaVersion.Should().Be(AppSchemaVersion.Current);
    }

    [Fact]
    public void AppRuntimeOptions_defaults_do_not_place_db_in_sync_root()
    {
        AppRuntimeOptions o = AppRuntimeOptions.FromAppSettings();
        Path.GetFullPath(o.RuntimeDatabasePath).Should().NotStartWith(Path.GetFullPath(o.DefaultSyncRoot));
    }

    [Fact]
    public void AppRuntimeOptions_reads_appsettings_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"patchouli-appsettings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path,
                """{"Patchouli":{"RuntimeDatabasePath":"C:/patchouli/runtime.sqlite","DefaultSyncRoot":"C:/patchouli/sync","DefaultStagingRoot":"C:/patchouli/staging","LogDirectory":"C:/patchouli/logs"},"MinerU":{"BaseUrl":"https://mineru.example.test","ModelVersion":"vlm","Token":"configured-token"}}""");
            PatchouliAppSettings settings = PatchouliAppSettings.Load(path);
            settings.Runtime.RuntimeDatabasePath.Should().Contain("patchouli");
            settings.MinerU.BaseUrl.Should().Be("https://mineru.example.test");
            settings.MinerU.Should().NotBeNull();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Legacy_use_mock_ocr_only_key_is_ignored_and_removed_by_field_level_save()
    {
        string root = Directory
            .CreateDirectory(Path.Combine(Path.GetTempPath(), $"patchouli-legacy-mock-{Guid.NewGuid():N}")).FullName;
        string path = Path.Combine(root, "settings.json");
        string runtimePath = Path.Combine(root, "runtime.sqlite").Replace("\\", "/");
        try
        {
            string legacyJson = $$"""
                                  {
                                    "Patchouli": {
                                      "RuntimeDatabasePath": "{{runtimePath}}",
                                      "RememberLastDatabase": true,
                                      "UseMockOcrOnly": true
                                    },
                                    "Ui": { "PaletteId": "legacy" }
                                  }
                                  """;
            await File.WriteAllTextAsync(path, legacyJson);
            PatchouliAppSettings loaded = PatchouliAppSettings.Load(path);
            Path.GetFullPath(loaded.Runtime.RuntimeDatabasePath).Should().Be(Path.GetFullPath(runtimePath));
            loaded.Runtime.RememberLastDatabase.Should().BeTrue();

            // A field-level save that does not touch "Patchouli" must still drop the removed key
            // instead of merging it forward from the legacy file.
            (await loaded.SaveFieldLevelAsync(path, new HashSet<string> { "Ui" })).IsSuccess.Should().BeTrue();
            string saved = await File.ReadAllTextAsync(path);
            saved.Should().NotContain("UseMockOcrOnly");
            Path.GetFullPath(PatchouliAppSettings.Load(path).Runtime.RuntimeDatabasePath).Should()
                .Be(Path.GetFullPath(runtimePath));
        }
        finally
        {
            TestTempFileCleanup.DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public void Runtime_environment_access_is_limited_to_the_linux_desktop_language()
    {
        string source = TestPaths.FromRepositoryRoot("src");
        IEnumerable<(string File, string Line)> accesses = Directory
            .EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => File.ReadLines(file)
                .Where(line => line.Contains("GetEnvironmentVariable") || line.Contains("SetEnvironmentVariable"))
                .Select(line => (File: file, Line: line.Trim())));

        (string File, string Line) access = accesses.Should().ContainSingle().Which;
        access.File.Should().Be(Path.Combine(source, "Patchouli.UI", "Localization", "UiText.cs"));
        const string language = "OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable(\"LANGUAGE\") : null";
        access.Line.Should().Contain(language);
        access.Line.Replace(language, "").Should().NotContain("GetEnvironmentVariable").And
            .NotContain("SetEnvironmentVariable");
    }

    [Fact]
    public void Logger_redacts_secret_values()
    {
        SimpleFileLogger.Redact("secret_value=sk-test-secret").Should().NotContain("sk-test-secret");
    }

    [Fact]
    public void Logger_does_not_write_provider_secret()
    {
        SimpleFileLogger.Redact("api_key: provider-secret-value").Should().NotContain("provider-secret-value");
    }

    [Fact]
    public void Agent_docs_live_under_agent_directory()
    {
        File.Exists(TestPaths.FromRepositoryRoot(".agents", "CONTEXT.md")).Should().BeTrue();
        File.Exists(TestPaths.FromRepositoryRoot(".agents", "domain.md")).Should().BeTrue();
        Directory.Exists(TestPaths.FromRepositoryRoot("docs")).Should().BeFalse();
    }

    [Fact]
    public void UI_version_info_viewmodel_exposes_version_schema_db_path()
    {
        using TemporaryAppSettingsFile settings = new();
        MainWindowViewModel vm = new(new TestClipboard(), settingsPath: settings.Path);
        vm.VersionInfo.Should().Contain("0.4.3").And.Contain("Schema").And.Contain(vm.RuntimeDatabasePath);
    }

    [Fact]
    public void Context_documents_queue_search_and_mcp_boundaries()
    {
        string r = File.ReadAllText(TestPaths.FromRepositoryRoot(".agents", "CONTEXT.md"));
        r.Should().Contain("triggers OCR, rebuilds indexes").And.Contain("SearchProfile").And
            .Contain("FTS index is rebuildable local cache");
    }

    [Fact]
    public void BuildInfo_has_no_prerelease_suffix()
    {
        BuildInfo.Version.Should().Be("0.4.3");
    }

    [Fact]
    public void Release_version_is_consistent_across_build_and_packaging_entry_points()
    {
        string[] files =
        [
            TestPaths.FromRepositoryRoot("Directory.Build.props"),
            TestPaths.FromRepositoryRoot("src", "Patchouli.Core", "BuildInfo.cs"),
            TestPaths.FromRepositoryRoot("scripts", "lib", "Packaging.fsx"),
            TestPaths.FromRepositoryRoot("packaging", "windows", "Patchouli.NET.iss")
        ];

        foreach (string file in files)
        {
            File.ReadAllText(file).Should().Contain("0.4.3").And.NotContain("0.3.5");
        }
    }

    [Fact]
    public void Release_readme_and_changelog_describe_the_current_delivered_version()
    {
        string readme = File.ReadAllText(TestPaths.FromRepositoryRoot("README.md"));
        string changelog = File.ReadAllText(TestPaths.FromRepositoryRoot("Changelog.md"));

        readme.Should().Contain($"当前版本：**{BuildInfo.Version}**")
            .And.Contain("dotnet fsi scripts/run-tests.fsx -- --suite Full")
            .And.NotContain("“设置 → 更新设置”可控制启动时自动检查更新")
            .And.NotContain("下一版：[MCP / CLI 显式 OCR 任务入口]");
        changelog.Should().Contain($"## {BuildInfo.Version}")
            .And.Contain("patchouli.extensions/3")
            .And.NotContain("向外部 Agent 自动安装、更新与清理将在后续版本提供");
    }

    [Fact]
    public void Macos_package_relocates_defaults_validates_plist_and_signs_bundle()
    {
        string script = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-macos.fsx"));
        script.Should().Contain("File.Move(defaults, Path.Combine(resources, \"appsettings.json\"))")
            .And.Contain("run \"plutil\" [\"-lint\"; plist]")
            .And.Contain("run \"codesign\" [\"--force\"; \"--sign\"; \"-\"; appDir]")
            .And.Contain("[\"--verify\"; \"--deep\"; \"--strict\"")
            .And.Contain("scripts/verify-macos-dmg.fsx").And.NotContain("--deep --sign");
    }

    [Fact]
    public void All_package_publish_commands_disable_shared_output_concurrency()
    {
        string[] scripts =
        [
            File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-windows.fsx")),
            File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-macos.fsx")),
            File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-linux.fsx"))
        ];
        string shared = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "lib", "Packaging.fsx"));
        shared.Should().Contain("\"publish\"; resolve \"src/Patchouli.UI/Patchouli.UI.csproj\"")
            .And.Contain("-m:1").And.Contain("-p:BuildInParallel=false")
            .And.Contain("-p:UseSharedCompilation=false").And.NotContain("Patchouli.Cli.csproj");
        foreach (string script in scripts)
        {
            script.Should().Contain("#load \"lib/Packaging.fsx\"").And
                .Contain("publish publishDir runtime configuration version");
        }
    }

    [Fact]
    public void Package_smoke_workflow_is_read_only_and_runs_production_packagers()
    {
        string workflow = File.ReadAllText(TestPaths.FromRepositoryRoot(".github", "workflows", "package-smoke.yml"));

        workflow.Should().Contain("pull_request:").And.Contain("contents: read")
            .And.Contain("scripts/package-windows.fsx").And.Contain("--smoke")
            .And.Contain("runs-on: macos-15")
            .And.Contain("scripts/package-macos.fsx -- --runtime osx-arm64")
            .And.Contain("scripts/package-linux.fsx -- --format deb")
            .And.Contain(".github/workflows/release.yml")
            .And.Contain("scripts/**/*.fsx")
            .And.Contain("scripts/Patchouli.ExtensionSchemas/**")
            .And.Contain("sidecar/Patchouli.Extensions.Compiler/**")
            .And.Contain("src/Patchouli.Extensions*/**")
            .And.Contain("actions/checkout@v7").And.Contain("actions/setup-dotnet@v6")
            .And.Contain("actions/upload-artifact@v7").And.NotContain("gh release")
            .And.NotContain("tags:").And.NotContain("contents: write");
    }

    [Fact]
    public void Release_workflow_packages_windows_and_macos_from_tags()
    {
        string workflow = File.ReadAllText(TestPaths.FromRepositoryRoot(".github", "workflows", "release.yml"));

        workflow.Should().Contain("tags:").And.Contain("scripts/package-windows.fsx").And
            .Contain("scripts/package-macos.fsx -- --runtime osx-arm64").And.Contain("scripts/publish-release.fsx").And
            .Contain("contents: write").And.Contain("GH_REPO: ${{ github.repository }}").And
            .Contain("actions/checkout@v7").And.Contain("actions/setup-dotnet@v6").And
            .Contain("actions/upload-artifact@v7").And.Contain("actions/download-artifact@v8");
    }

    [Fact]
    public void Source_migrations_exclude_legacy_layout_schema()
    {
        string[] names = Directory.GetFiles(TestPaths.MigrationsDirectory, "*.sql")
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

        names.Should().Contain("005_create_pages_and_document_trees.sql");
        names.Should().NotContain([
            "005_create_pages_and_layout.sql",
            "014_add_table_cell_metadata.sql",
            "024_add_layout_revision_source_basis.sql"
        ]);
        names.Should().NotContain(name => name.Contains("layout", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Windows_package_cleans_publish_dir_and_install_migrations()
    {
        string script = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-windows.fsx"));
        string shared = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "lib", "Packaging.fsx"));
        string iss = File.ReadAllText(TestPaths.FromRepositoryRoot("packaging", "windows", "Patchouli.NET.iss"));

        script.Should().Contain("cleanOutput publishDir");
        shared.Should().Contain("legacy layout schema files").And.Contain("Directory.Delete(path, true)");
        iss.Should().Contain("[InstallDelete]").And.Contain(@"{app}\migrations");
    }

    [Fact]
    public void Windows_smoke_package_uses_an_isolated_installer_identity()
    {
        string script = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-windows.fsx"));
        string iss = File.ReadAllText(TestPaths.FromRepositoryRoot("packaging", "windows", "Patchouli.NET.iss"));

        script.Should().Contain("has \"--smoke\" args")
            .And.Contain("productionAppId")
            .And.Contain("smokeAppId")
            .And.Contain("/DAppId={appId}")
            .And.Contain("-smoke-setup");
        iss.Should().Contain("AppId={#AppId}")
            .And.Contain("UsePreviousAppDir=yes");

        string productionAppId = ExtractFSharpAssignment(script, "productionAppId");
        string smokeAppId = ExtractFSharpAssignment(script, "smokeAppId");
        smokeAppId.Should().NotBe(productionAppId);
    }

    private static string ExtractFSharpAssignment(string script, string variable)
    {
        string line = script.Split('\n', StringSplitOptions.TrimEntries)
            .Single(candidate => candidate.StartsWith("let " + variable + " =", StringComparison.Ordinal));
        return line[(line.IndexOf('"') + 1)..line.LastIndexOf('"')];
    }

    [Fact]
    public void Csl_runtime_uses_managed_fsharp_citeproc_and_keeps_rust_tool_conventions()
    {
        string packages = File.ReadAllText(TestPaths.FromRepositoryRoot("Directory.Packages.props"));
        string infrastructure = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.Infrastructure", "Patchouli.Infrastructure.csproj"));
        string windowsPackage = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-windows.fsx"));
        string macosPackage = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-macos.fsx"));
        string rustTools = File.ReadAllText(TestPaths.FromRepositoryRoot("sidecar", "README.md"));

        packages.Should().Contain("Fsharp.Citeproc");
        infrastructure.Should().Contain("Fsharp.Citeproc");
        windowsPackage.Should().NotContain("patchouli-hayagriva");
        macosPackage.Should().NotContain("patchouli-hayagriva");
        rustTools.Should().Contain("typst/biblatex").And.Contain("sidecar/**/target/");
    }

    [Fact]
    public void Readme_documents_the_current_rust_release_helper()
    {
        string readme = File.ReadAllText(TestPaths.FromRepositoryRoot("README.md"));

        readme.Should().Contain("sidecar/biblatex-helper")
            .And.Contain("typst/biblatex 0.12.0")
            .And.Contain("cargo build --release --locked --manifest-path sidecar/biblatex-helper/Cargo.toml")
            .And.NotContain("sidecar/patchouli-shell-sidecar")
            .And.NotContain("Bashkit 0.14.4");
    }

    [Fact]
    public void About_lists_fsharp_citeproc_instead_of_hayagriva()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Select(library => library.Name).Should()
            .Contain("Fsharp.Citeproc").And.NotContain("Hayagriva");
    }

    [Fact]
    public void About_lists_current_rust_text_dependencies()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Select(library => library.Name).Should().NotContain("Bashkit");
        about.ThirdPartyLibraries.Should().Contain(library => library.Name == "typst/biblatex" &&
                                                              library.License == "MIT / Apache-2.0");
    }

    [Fact]
    public void About_lists_corvus_toon_system_text_json()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Should().Contain(library =>
            library.Name == "Corvus.Toon.SystemTextJson" &&
            library.License == "Apache-2.0" &&
            library.Url == "https://github.com/corvus-dotnet/Corvus.JsonSchema");
    }

    [Fact]
    public void About_lists_ndl_koten_ocr_lite_with_cc_by_license_and_upstream_url()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Should().Contain(library =>
            library.Name == "NDL古典籍OCR-Lite" &&
            library.License == "CC-BY-4.0" &&
            library.Url == "https://github.com/ndl-lab/ndlkotenocr-lite");
    }

    [Fact]
    public void About_lists_ndlocr_lite_with_cc_by_license_and_upstream_url()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Should().Contain(library =>
            library.Name == "NDLOCR-Lite" &&
            library.License == "CC-BY-4.0" &&
            library.Url == "https://github.com/ndl-lab/ndlocr-lite");
    }

    [Fact]
    public void About_lists_rapidocr_with_apache_license_and_upstream_url()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Should().Contain(library =>
            library.Name == "RapidOCR" &&
            library.License == "Apache-2.0" &&
            library.Url == "https://github.com/RapidAI/RapidOCR");
    }

    [Fact]
    public void About_lists_rapidocr_model_distribution_with_modelscope_source()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        about.ThirdPartyLibraries.Should().Contain(library =>
            library.Name == "RapidOCR Models (PP-OCRv6, ModelScope)" &&
            library.License == "Apache-2.0" &&
            library.Url == "https://www.modelscope.cn/models/RapidAI/RapidOCR");
    }

    [Fact]
    public void About_lists_shipped_runtime_dependencies_with_licenses_and_upstream_urls()
    {
        using TemporaryAppSettingsFile settings = new();
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path));

        (string Name, string License, string Url)[] expected =
        [
            ("CommunityToolkit.Mvvm", "MIT", "https://github.com/CommunityToolkit/dotnet"),
            ("System.Reactive (Rx.NET)", "MIT", "https://github.com/dotnet/reactive"),
            ("Lucide", "ISC", "https://github.com/lucide-icons/lucide"),
            ("SQLitePCLRaw", "Apache-2.0", "https://github.com/ericsink/SQLitePCL.raw"),
            ("SQLite", "Public Domain", "https://sqlite.org/"),
            ("SkiaSharp", "MIT", "https://github.com/mono/SkiaSharp"),
            ("Microsoft.ML.OnnxRuntime", "MIT", "https://github.com/microsoft/onnxruntime"),
            ("OpenccNetLib", "MIT", "https://github.com/laisuk/OpenccNet"),
            ("ProDataGrid", "MIT", "https://github.com/wieslawsoltes/ProDataGrid"),
            ("AvaloniaRichEditor", "MIT", "https://github.com/centwon/AvaloniaRichEditor"),
            ("LiveMarkdown.Avalonia", "Apache-2.0", "https://github.com/DearVa/LiveMarkdown.Avalonia"),
            ("LiveMarkdown.Avalonia.Mermaid", "Apache-2.0", "https://github.com/DearVa/LiveMarkdown.Avalonia"),
            ("Iciclecreek.Avalonia.Terminal", "MIT", "https://github.com/tomlm/Iciclecreek.Avalonia.Terminal"),
            ("Porta.Pty", "MIT", "https://github.com/tomlm/Porta.Pty"),
            ("FSharp.Core", "MIT", "https://github.com/dotnet/fsharp"),
            ("FSharp.Compiler.Service", "MIT", "https://github.com/dotnet/fsharp"),
            ("System.Reflection.MetadataLoadContext", "MIT", "https://github.com/dotnet/runtime"),
            ("FSharp.ModelsDev", "MIT", "https://github.com/kwadraten/FSharp.ModelsDev"),
            ("Blake3.NET", "BSD-2-Clause", "https://github.com/xoofx/Blake3.NET"),
            ("BLAKE3", "CC0 / Apache-2.0", "https://github.com/BLAKE3-team/BLAKE3"),
            ("NSec.Cryptography", "MIT", "https://github.com/ektrah/nsec"),
            ("libsodium", "ISC", "https://github.com/jedisct1/libsodium"),
            ("SourceGear.sqlite3", "Public Domain", "https://github.com/sourcegear/sqlite-builds"),
            ("Skia", "BSD-3-Clause", "https://github.com/google/skia"),
            ("HtmlAgilityPack", "MIT", "https://github.com/zzzprojects/html-agility-pack"),
            ("YamlDotNet", "MIT", "https://github.com/aaubry/YamlDotNet"),
            ("PaddleOCR / PP-DocLayoutV3", "Apache-2.0", "https://github.com/PaddlePaddle/PaddleOCR"),
            ("DocLayout-YOLO", "AGPL-3.0", "https://github.com/opendatalab/DocLayout-YOLO")
        ];

        foreach ((string name, string license, string url) in expected)
        {
            about.ThirdPartyLibraries.Should().Contain(library =>
                library.Name == name && library.License == license && library.Url == url);
        }

        about.ThirdPartyLibraries.Select(library => library.Name).Should().OnlyHaveUniqueItems();
        about.ThirdPartyLibraries.Should()
            .OnlyContain(library => library.Url.StartsWith("https://", StringComparison.Ordinal));
    }

    [Fact]
    public async Task About_third_party_link_click_goes_through_shared_link_navigator()
    {
        using TemporaryAppSettingsFile settings = new();
        TaskCompletionSource<Uri> confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Uri> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkNavigator navigator = new(
            _ => Task.CompletedTask,
            uri =>
            {
                confirmed.TrySetResult(uri);
                return Task.FromResult(true);
            },
            uri =>
            {
                opened.TrySetResult(uri);
                return Task.FromResult(true);
            },
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path),
            navigator);
        ThirdPartyLibrary library = about.ThirdPartyLibraries.Single(entry => entry.Name == "Avalonia");

        library.OpenUrlCommand.Execute(library.Url);

        (await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5))).AbsoluteUri.Should().Be(library.Url);
        (await opened.Task.WaitAsync(TimeSpan.FromSeconds(5))).AbsoluteUri.Should().Be(library.Url);
    }

    [Fact]
    public async Task About_third_party_link_declined_confirmation_does_not_open_external_app()
    {
        using TemporaryAppSettingsFile settings = new();
        TaskCompletionSource<Uri> confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int openAttempts = 0;
        LinkNavigator navigator = new(
            _ => Task.CompletedTask,
            uri =>
            {
                confirmed.TrySetResult(uri);
                return Task.FromResult(false);
            },
            _ =>
            {
                openAttempts++;
                return Task.FromResult(true);
            },
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);
        AboutViewModel about = new(new MainWindowViewModel(new TestClipboard(), settingsPath: settings.Path),
            navigator);
        ThirdPartyLibrary library = about.ThirdPartyLibraries.Single(entry => entry.Name == "Avalonia");

        library.OpenUrlCommand.Execute(library.Url);

        (await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5))).AbsoluteUri.Should().Be(library.Url);
        openAttempts.Should().Be(0);
    }

    [Fact]
    public void Macos_plist_describes_supported_user_selected_locations()
    {
        string plist = File.ReadAllText(TestPaths.FromRepositoryRoot("packaging", "macos", "Info.plist.template"));
        foreach (string key in new[]
                 {
                     "NSDesktopFolderUsageDescription", "NSDocumentsFolderUsageDescription",
                     "NSDownloadsFolderUsageDescription", "NSNetworkVolumesUsageDescription",
                     "NSRemovableVolumesUsageDescription"
                 })
        {
            plist.Should().Contain($"<key>{key}</key>");
        }
    }

    [Fact]
    public void Macos_package_builds_and_bundles_filesystem_helper()
    {
        string script = File.ReadAllText(TestPaths.FromRepositoryRoot("scripts", "package-macos.fsx"));
        string project = File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.Infrastructure",
            "Patchouli.Infrastructure.csproj"));
        script.Should().Contain("patchouli-macos-fs").And.Contain("libpatchouli-macos-fs.dylib");
        script.Should().Contain("osx-arm64").And.Contain("then \"arm64\" else \"x86_64\"").And
            .Contain("osx-x64").And.Contain("\"-arch\"; architecture");
        project.Should().Contain("'$(RuntimeIdentifier)' == 'osx-arm64'").And.Contain("arm64").And
            .Contain("'$(RuntimeIdentifier)' == 'osx-x64'").And.Contain("x86_64").And
            .Contain("-arch $(MacOSFsHelperArchitecture)");

        string helperSource = TestPaths.FromRepositoryRoot("sidecar", "patchouli-macos-fs", "patchouli_macos_fs.m");
        string helperHeader = TestPaths.FromRepositoryRoot("sidecar", "patchouli-macos-fs", "patchouli_macos_fs.h");
        File.Exists(helperSource).Should().BeTrue();
        File.Exists(helperHeader).Should().BeTrue();
    }

    [Fact]
    public void ADR_records_mineru_as_product_ocr_provider()
    {
        string adr =
            File.ReadAllText(TestPaths.FromRepositoryRoot(".agents", "adr",
                "0014-use-mineru-as-first-product-ocr-provider.md"));
        adr.Should().Contain("MinerU").And.Contain("first product OCR/layout path");
    }

    [Fact]
    public void UI_theme_avoids_incompatible_huskui_fluenticons_chain()
    {
        File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Patchouli.UI.csproj")).Should()
            .NotContain("Huskui.Avalonia");
        File.ReadAllText(TestPaths.FromRepositoryRoot("Directory.Packages.props")).Should()
            .NotContain("Huskui.Avalonia");
        File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "App.axaml")).Should()
            .NotContain("HuskuiTheme");
    }

    [Fact]
    public async Task HostServices_default_settings_register_product_ocr_adapters()
    {
        string root = Path.Combine(Path.GetTempPath(), $"patchouli-appservices-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "runtime.sqlite");
        HostServices? services = null;
        try
        {
            AppRuntimeOptions runtime = PatchouliAppSettings.Default().Runtime with
            {
                RuntimeDatabasePath = path, DefaultSyncRoot = Path.Combine(root, "sync"),
                DefaultStagingRoot = Path.Combine(root, "staging"), LogDirectory = Path.Combine(root, "logs")
            };
            services = await HostServices.CreateAsync(path, PatchouliAppSettings.Default() with { Runtime = runtime },
                Path.Combine(root, "settings.json"), appPaths: new TestAppPaths(root));
            // MinerU alone retains the built-in transport. Other product engines are real FSX
            // packages discovered through the same runtime used for queue admission and MCP.
            services.OcrAdapters.ListCapabilities().Select(x => x.EngineId).Should()
                .Equal(OcrEngineIds.MinerU);
            services.OcrEngineRuntime.ListDefinitions().Select(definition => definition.EngineId).Should()
                .BeEquivalentTo([
                    OcrEngineIds.MinerU, OcrEngineIds.MultimodalLlm, OcrEngineIds.NdlKoten,
                    OcrEngineIds.NdlLite, OcrEngineIds.RapidOcr, "ovisocr3", "oxr"
                ]);
            services.OcrAdapters.GetAdapter(OcrEngineIds.Mock).Should().BeNull();
            services.OcrAdapters.GetAdapter(OcrEngineIds.LocalPlaceholder).Should().BeNull();
        }
        finally
        {
            if (services is not null)
            {
                await services.ShutdownAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private sealed class TestClipboard : IClipboardService
    {
        public Task SetTextAsync(string text)
        {
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync()
        {
            return Task.FromResult<string?>(null);
        }
    }
}
