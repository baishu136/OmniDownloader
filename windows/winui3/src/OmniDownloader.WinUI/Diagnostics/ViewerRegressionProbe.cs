#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static class ViewerRegressionProbe
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object? Field(object instance, string name) => instance.GetType().GetField(name, Flags)!.GetValue(instance);

    internal static void Start(string output)
    {
        var services = AppServices.Current;
        var local = services.LocalState.Current;
        local.HasCompletedOnboarding = true;
        local.IsMiniMode = true;
        local.AutoCheckAppUpdates = local.AutoUpdateEngine = false;
        local.Theme = "dark";
        local.BackdropStyle = "acrylic";
        NativeShellHelper.InitializeThemeResources(local.AccentColor);
        var window = new MainWindow();
        window.Activate();
        var root = (Grid)window.Content;
        var checks = new Dictionary<string, bool>();
        var materials = new List<string>();
        var timings = new List<long>();
        var paging = new List<object>();
        void Write(string? error) => File.WriteAllText(output + ".json",
            JsonSerializer.Serialize(new { checks, error, materials, timings, paging }));
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(90);
                if (Environment.GetEnvironmentVariable("OMNI_INTERRUPT_SPLASH") == "1")
                    ((SplashTransition?)Field(window, "_splash"))?.Finish();
                await window.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(4));
                await Task.Delay(250);
                checks["splash"] = window.SplashRemoved && ((Image)root.FindName("StartupIcon")).Source is null;
                checks["mini"] = window.AppWindow.IsVisible && ((FrameworkElement)root.FindName("TitleMiniModeBtn")).Visibility == Visibility.Collapsed;

                string Material() => NativeShellHelper.AppliedMaterial(window) ?? "none";
                materials.Add(Material());
                foreach (var on in new[] {true, false})
                {
                    var watch = Stopwatch.StartNew();
                    ScreenCaptureMonitor.SimulateCapture = on;
                    while (watch.ElapsedMilliseconds < 2000 && (ScreenCaptureMonitor.IsCaptureProcessRunning != on ||
                        Material() == materials.Last())) await Task.Delay(20);
                    timings.Add(watch.ElapsedMilliseconds);
                    materials.Add(Material());
                    checks["capture-" + on] = ScreenCaptureMonitor.IsCaptureProcessRunning == on &&
                        (on ? Material() != materials[0] : Material() == materials[0]) &&
                        NativeShellHelper.ActiveBackdropTransitionCount == 0;
                }

                window.AppWindow.Hide();
                await Task.Delay(200);
                ScreenCaptureMonitor.SimulateCapture = true;
                window.AppWindow.Show();
                await Task.Delay(1100);
                checks["capture-after-restore"] = Material() == materials[1] && ScreenCaptureMonitor.IsCaptureProcessRunning;
                ScreenCaptureMonitor.SimulateCapture = false;
                await Task.Delay(1350);
                checks["restore-native"] = Material() == materials[0] && !ScreenCaptureMonitor.IsCaptureProcessRunning;

                var entries = new[] { "copy_path", "copy_url", "locate_folder", "play_video", "retry" }
                    .Select(name => new NativeImageEntry { Title = name,
                        LocalFilePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", name + ".png") }).ToArray();
                if (Environment.GetEnvironmentVariable("OMNI_GALLERY_FIXTURES") is { Length: > 0 } folder)
                    entries = entries.Concat(Directory.GetFiles(folder)
                        .Where(path => Path.GetExtension(path) is ".jpg" or ".png")
                        .OrderBy(path => path)
                        .Select(path => new NativeImageEntry { Title = Path.GetFileName(path), LocalFilePath = path })).ToArray();
                var thumb = new Image { Width = 72, Height = 72, Source = new BitmapImage(new Uri(entries[0].LocalFilePath!)) };
                var card = new Border { Width = 340, Height = 92, Child = thumb };
                Grid.SetRow(card, 1);
                root.Children.Insert(0, card);
                await Task.Delay(300);
                var origin = WorkspaceTransitionOrigin.TryCapture(card, window.WorkspaceHostArea, thumb.Source);
                checks["thumbnail"] = origin?.HasThumbnailOrigin == true;
                var host = (ContentControl)root.FindName("WorkspaceContentHost");
                var gallery = new NativeImageGalleryView(services, "QA", entries);
                window.ShowWorkspace(gallery, origin);
                await Task.Delay(750);
                var picture = (Image)gallery.FindName("Picture");
                var overlay = (Image)gallery.FindName("TransitionCenterImage");
                var thumbs = (IReadOnlyList<GalleryThumbItem>)Field(gallery, "_thumbItems")!;
                bool Matches(int expected) => thumbs[expected].IsSelected && thumbs.Count(t => t.IsSelected) == 1 &&
                    picture.Source is not null && overlay.Visibility == Visibility.Collapsed &&
                    overlay.Source is null && (int)Field(gallery, "_index")! == expected &&
                    Field(gallery, "_bytes") is byte[] bytes && bytes.SequenceEqual(File.ReadAllBytes(entries[expected].LocalFilePath!));
                checks["enter"] = Matches(0);
                void PageBy(bool next) => gallery.GetType().GetMethod(next ? "Next_Click" : "Previous_Click", Flags)!
                    .Invoke(gallery, new object[] { gallery, new RoutedEventArgs() });
                async Task MeasurePage(string test, Stopwatch clock, int expected, double handlerMs)
                {
                    while (clock.ElapsedMilliseconds < 1800 &&
                           (overlay.Visibility == Visibility.Visible ||
                            (int)Field(gallery, "_pendingPictureRevealGen")! != 0 ||
                            Field(gallery, "_bytes") is null))
                        await Task.Delay(8);
                    paging.Add(new { test, handlerMs, settledMs = clock.ElapsedMilliseconds });
                    checks[test] = Matches(expected);
                }
                var clock = Stopwatch.StartNew();
                PageBy(true);
                await MeasurePage("cached", clock, 1, clock.Elapsed.TotalMilliseconds);
                await Task.Delay(200);
                checks["same-size"] = Matches(1);
                var index = 1;
                double handlerMs = 0;
                for (var i = 0; i < 39; i++)
                {
                    var next = i % 3 != 0;
                    clock.Restart();
                    PageBy(next);
                    handlerMs += clock.Elapsed.TotalMilliseconds;
                    index = (index + (next ? 1 : -1) + entries.Length) % entries.Length;
                    if (i % 4 == 0) await Task.Delay(25);
                }
                await MeasurePage("burst-settled", clock, index, handlerMs);
                await Task.Delay(150);
                checks["burst"] = Matches(index);
                if (entries.Length > 5)
                {
                    for (int i = 5; i < entries.Length; i++)
                    {
                        clock.Restart();
                        gallery.GetType().GetMethod("FilmstripThumb_Click", Flags)!.Invoke(gallery,
                            new object[] { new Button { Tag = thumbs[i] }, new RoutedEventArgs() });
                        await MeasurePage("thumb-" + i, clock, i, clock.Elapsed.TotalMilliseconds);
                        await Task.Delay(45);
                    }
                }
                ((Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)gallery.FindName("SidebarToggleBtn")).IsChecked = true;
                gallery.GetType().GetMethod("InfoTab_Click", Flags)!.Invoke(gallery, new object[] { gallery, new RoutedEventArgs() });
                await Task.Delay(350);
                checks["details"] = ((StackPanel)gallery.FindName("InfoMetadataRowsHost")).Children.Count > 0;
                window.CloseWorkspace();
                await Task.Delay(550);
                checks["exit"] = host.Visibility == Visibility.Collapsed && host.Content is null;
                gallery = new NativeImageGalleryView(services, "QA", entries);
                window.ShowWorkspace(gallery, origin);
                await Task.Delay(650);
                PageBy(true);
                window.CloseWorkspace();
                await Task.Delay(550);
                checks["close-during-page"] = host.Visibility == Visibility.Collapsed && host.Content is null;
                window.ShowWorkspace(new NativeImageGalleryView(services, "QA", entries), origin);
                await Task.Delay(95);
                window.CloseWorkspace();
                await Task.Delay(600);
                checks["reverse"] = host.Visibility == Visibility.Collapsed && host.Content is null;
                Write(null);
                window.Vm.PrepareShutdown();
                await Task.Delay(100);
                Environment.Exit(checks.Values.All(x => x) ? 0 : 2);
            }
            catch (Exception error) { Write(error.ToString()); Environment.Exit(1); }
        });
    }
}
#endif
