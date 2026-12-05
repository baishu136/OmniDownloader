using System.Text.Json;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class WorkspaceFusionStateTests
{
    [Fact]
    public void ExistingProfiles_DefaultToIndependentWorkspaceWithoutChangingTheirMaterial()
    {
        WithProfile(directory =>
        {
            File.WriteAllText(Path.Combine(directory, "winui_state.json"),
                "{\"Theme\":\"dark\",\"BackdropStyle\":\"aero\",\"Language\":\"ja\"}");
            using var state = new LocalStateService(directory);
            Assert.False(state.Current.WorkspaceBackgroundFusionEnabled);
            Assert.Equal("aero", state.Current.BackdropStyle);
            Assert.Equal("dark", state.Current.Theme);
            Assert.Equal("ja", state.Current.Language);
        });
    }

    [Fact]
    public void FusionSelection_SurvivesRestartAndUnrelatedAppearanceChanges()
    {
        WithProfile(directory =>
        {
            using (var state = new LocalStateService(directory))
            {
                state.Current.WorkspaceBackgroundFusionEnabled = true;
                state.Current.BackdropStyle = "halftone";
                state.Current.Theme = "light";
                state.Save();
            }
            using (var state = new LocalStateService(directory))
            {
                Assert.True(state.Current.WorkspaceBackgroundFusionEnabled);
                state.Current.BackdropStyle = "acrylic";
                state.Current.Theme = "dark";
                state.Current.AccentColor = "#0078D4";
                state.Save();
            }
            using (var state = new LocalStateService(directory))
            {
                Assert.True(state.Current.WorkspaceBackgroundFusionEnabled);
                Assert.Equal("acrylic", state.Current.BackdropStyle);
                state.Current.WorkspaceBackgroundFusionEnabled = false;
                state.Save();
            }
            using var reloaded = new LocalStateService(directory);
            Assert.False(reloaded.Current.WorkspaceBackgroundFusionEnabled);
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "winui_state.json")));
            Assert.False(json.RootElement.GetProperty("WorkspaceBackgroundFusionEnabled").GetBoolean());
        });
    }

    private static void WithProfile(Action<string> check)
    {
        var directory = Path.Combine(Path.GetTempPath(), "OmniWorkspaceFusion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { check(directory); }
        finally
        {
            var absolute = Path.GetFullPath(directory);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), absolute, StringComparison.OrdinalIgnoreCase);
            Directory.Delete(absolute, recursive: true);
        }
    }
}
