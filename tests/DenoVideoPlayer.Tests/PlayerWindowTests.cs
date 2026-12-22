using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;
using DenoVideoPlayer.Views;

namespace DenoVideoPlayer.Tests;

[Collection(WindowTestCollection.Name)]
public sealed class PlayerWindowTests(WindowHost host)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task PressingASliderThumbAtEitherEndKeepsItsValue(double end) => host.RunPlayer(new(), (window, vm, _) =>
    {
        vm.Duration = 7200;
        vm.TimePos = 7200 * end;
        vm.Volume = 100 * end;

        PressAt(window.SeekBar, ThumbCentre(window.SeekBar));
        PressAt(window.VolumeBar, ThumbCentre(window.VolumeBar));

        Assert.Equal(7200 * end, window.SeekBar.Value, 1e-6);
        Assert.Equal(100 * end, vm.Volume, 1e-6);
        return Task.CompletedTask;
    });

    [Fact]
    public Task WithNothingOpenTheSeekBarIsEmptyAndThePlayButtonOffersPlay() => host.RunPlayer(new(), (window, vm, _) =>
    {
        var play = WindowHost.Descendants<Button>(window).Single(button => ReferenceEquals(button.Command, vm.PlayPauseCommand));
        Assert.Equal("\uE768", play.Content); // Segoe Fluent Icons의 Play
        Assert.True(ThumbCentre(window.SeekBar) < window.SeekBar.ActualWidth / 2);

        vm.TimePos = 30; // 길이를 알려 주지 않는 파일
        Assert.True(ThumbCentre(window.SeekBar) < window.SeekBar.ActualWidth / 2);
        return Task.CompletedTask;
    });

    [Fact]
    public Task PressingASliderPutsTheThumbCentreUnderThePointer() => host.RunPlayer(new(), (window, vm, _) =>
    {
        vm.Duration = 7200;
        foreach (var slider in new[] { window.SeekBar, window.VolumeBar })
        {
            foreach (var x in new[] { 9, 30, slider.ActualWidth - 9 })
            {
                PressAt(slider, x);
                Assert.Equal(x, ThumbCentre(slider), 0.5);
            }
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task TrimHandleSitsWhereTheSeekBarGivesTheSameTime() => host.RunPlayer(new(), async (window, vm, _) =>
    {
        vm.Duration = 100;
        vm.IsTrimMode = true;
        vm.TrimInSec = 25;
        await WindowHost.Settle();

        PressAt(window.SeekBar, Canvas.GetLeft(window.TrimInThumb) + window.TrimInThumb.Width / 2);

        Assert.Equal(25, window.SeekBar.Value, 1e-6);
    });

    [Theory]
    [InlineData(0.05, null, null, 300, 0.0, null)]   // 100 ms보다 짧은 파일의 IN
    [InlineData(0.05, null, null, -300, null, 0.05)] // 100 ms보다 짧은 파일의 OUT
    [InlineData(10, null, 0.04, 300, 0.0, 0.04)]     // 키보드로 시작점 바로 뒤에 잡은 OUT
    [InlineData(10, 9.97, null, -300, 9.97, 10.0)]   // 키보드로 끝 바로 앞에 잡은 IN
    public Task TrimHandleStaysInsideTheMediaWhenUnderATenthOfASecondIsLeft(
        double duration, double? inSec, double? outSec, double drag, double? expectedIn, double? expectedOut)
        => host.RunPlayer(new(), (window, vm, _) =>
        {
            vm.Duration = duration;
            vm.TrimInSec = inSec;
            vm.TrimOutSec = outSec;

            var handle = drag > 0 ? window.TrimInThumb : window.TrimOutThumb;
            handle.RaiseEvent(new DragDeltaEventArgs(drag, 0));

            Assert.Equal(expectedIn, vm.TrimInSec);
            Assert.Equal(expectedOut, vm.TrimOutSec);
            return Task.CompletedTask;
        });

    [Fact]
    public Task WheelOverTheTrimRangeTextChangesTheVolumeLikeTheSpaceBesideIt() => host.RunPlayer(new(), (window, vm, _) =>
    {
        typeof(MainViewModel).GetProperty(nameof(vm.CurrentMedia))!.SetValue(vm, new MediaItem(@"C:\clip.mp4"));
        var text = WindowHost.Descendants<Run>(window.BottomBar).First();
        var beside = (IInputElement)((TextBlock)text.Parent).Parent;

        vm.Volume = 50;
        Wheel(beside);
        var expected = vm.Volume;
        vm.Volume = 50;
        Wheel(text);

        Assert.Equal(55, expected);
        Assert.Equal(expected, vm.Volume);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ClosingWhileSpaceIsHeldSavesTheSpeedFromBeforeTheHold()
        => host.RunPlayer(new AppSettings { PlaybackRate = 1.25 }, async (window, vm, saved) =>
        {
            var doubled = new TaskCompletionSource();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.Speed) && vm.Speed == 2.0) doubled.TrySetResult();
            };
            PressKey(window, Key.Space);
            await doubled.Task;

            window.Close();

            Assert.Equal(1.25, saved.Load().PlaybackRate);
        });

    [Theory]
    [InlineData(Key.M, false)]
    [InlineData(Key.Right, false)]
    [InlineData(Key.A, false)]
    [InlineData(Key.Escape, true)] // 편집만 취소하고 전체화면은 유지하는 Esc
    public Task AnyKeyBringsHiddenFullscreenControlsBack(Key key, bool trimming) => host.RunPlayer(new(), (window, vm, _) =>
    {
        vm.IsFullscreen = true;
        vm.IsTrimMode = trimming;
        window.ImmersiveFullscreenBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.NotEqual(Visibility.Visible, window.TopBar.Visibility);
        Assert.NotEqual(Visibility.Visible, window.BottomBar.Visibility);

        PressKey(window, key);

        Assert.True(vm.IsFullscreen);
        Assert.Equal(Visibility.Visible, window.TopBar.Visibility);
        Assert.Equal(Visibility.Visible, window.BottomBar.Visibility);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EveryButtonIsNamedInTheLanguageOnScreen() => host.RunPlayer(new(), async (player, vm, _) =>
    {
        var windows = new Window[]
        {
            player,
            new RecentWindow(),
            new PlaylistWindow { DataContext = vm },
            new HelpWindow(),
            new SettingsWindow(new AppSettings()),
            new UpdatePromptWindow("title", "message", "update", "cancel"),
        };
        try
        {
            await WindowHost.Settle();
            var buttons = windows.SelectMany(WindowHost.Descendants<Button>).ToList();
            var iconButtons = buttons.Where(button => button.Content is string text && text.Any(IsIconGlyph)).ToList();
            var korean = iconButtons.ToDictionary(button => button, SpokenName);

            Assert.NotEmpty(iconButtons);
            Assert.All(buttons, button => Assert.False(
                string.IsNullOrWhiteSpace(SpokenName(button)) || SpokenName(button).Any(IsIconGlyph)));
            Assert.All(buttons.Except(iconButtons).Where(button => button.Content is string { Length: > 0 }),
                button => Assert.Equal(button.Content, SpokenName(button)));

            LocalizationService.Apply(LocalizationService.English);
            await WindowHost.Settle();

            Assert.All(iconButtons, button => Assert.NotEqual(korean[button], SpokenName(button)));
        }
        finally
        {
            LocalizationService.Apply(LocalizationService.Korean);
            foreach (var window in windows.Skip(1)) window.Close();
        }
    });

    private static string SpokenName(Button button) => UIElementAutomationPeer.CreatePeerForElement(button).GetName();

    private static bool IsIconGlyph(char c) => char.GetUnicodeCategory(c) == UnicodeCategory.PrivateUse;

    private static double ThumbCentre(Slider slider)
    {
        slider.UpdateLayout();
        var track = (Track)slider.Template.FindName("PART_Track", slider);
        return track.Thumb.TransformToAncestor(slider).Transform(new Point(track.Thumb.ActualWidth / 2, 0)).X;
    }

    private static void PressAt(Slider slider, double x) => MainWindow.ApplyMousePosToSlider(slider, new Point(x, 0));

    private static void Wheel(IInputElement target) => target.RaiseEvent(
        new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.MouseWheelEvent });

    private static void PressKey(MainWindow window, Key key)
    {
        foreach (var routedEvent in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
        {
            var press = new KeyEventArgs(Keyboard.PrimaryDevice, new KeySource(), 0, key) { RoutedEvent = routedEvent };
            window.Root.RaiseEvent(press);
            if (press.Handled) return;
        }
    }

    // KeyEventArgs는 입력을 낸 화면을 요구하지만 띄우지 않은 창에는 없다.
    private sealed class KeySource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = null!;
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }
}
