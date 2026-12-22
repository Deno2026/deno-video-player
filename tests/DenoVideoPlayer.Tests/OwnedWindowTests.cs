using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;
using DenoVideoPlayer.Views;

namespace DenoVideoPlayer.Tests;

/// <summary>플레이어가 거느리는 창. 사용자 화면에 보이지 않게 모니터 밖에 띄운다.</summary>
[Collection(WindowTestCollection.Name)]
public sealed class OwnedWindowTests(WindowHost host)
{
    private const double OffScreen = -20000;
    private const string RecentFile = @"C:\clip.mp4";

    [Fact]
    public Task RecentPanelClosesAfterARightClickWithoutAMenu() => WithRecentPanel((panel, _) =>
    {
        RightClick(WindowHost.Descendants<TextBlock>(panel).First());
        panel.HideSlide();

        Assert.False(panel.IsInteractionActive);
        Assert.False(panel.IsShown);
    });

    [Fact]
    public Task PlaylistPanelClosesAfterARightClickWithoutAMenu() => host.Run(async () =>
    {
        var panel = new PlaylistWindow { Left = OffScreen, Top = OffScreen, Height = 400 };
        try
        {
            panel.ShowSlide();
            await WindowHost.Settle();

            RightClick(WindowHost.Descendants<TextBlock>(panel).First());
            panel.HideSlide();

            Assert.False(panel.IsInteractionActive);
            Assert.False(panel.IsShown);
        }
        finally { panel.Close(); }
    });

    [Fact]
    public Task RecentPanelStaysOpenOnlyWhileAnItemMenuIsOpen() => WithRecentPanel((panel, vm) =>
    {
        var row = VisualDescendants(panel).OfType<Grid>().First(grid => grid.ContextMenu is not null);
        var menu = row.ContextMenu!;
        menu.Opacity = 0; // 팝업은 모니터 안으로 밀려 들어오므로 보이지 않게 연다.

        RightClick(row);
        menu.PlacementTarget = row;
        menu.IsOpen = true;
        panel.HideSlide();
        Assert.True(panel.IsInteractionActive);
        Assert.True(panel.IsShown);

        // 메뉴에서 그 항목을 제거하면 항목이 먼저 사라져서 WPF가 ContextMenuClosing을 올리지 않는다.
        vm.RemoveRecent(RecentFile, save: false);
        menu.IsOpen = false;
        panel.HideSlide();
        Assert.False(panel.IsInteractionActive);
        Assert.False(panel.IsShown);
    });

    [Fact]
    public Task RecentPanelStaysOpenWhileItsScrollBarMenuIsOpen() => WithRecentPanel((panel, _) =>
    {
        var scrollBar = VisualDescendants(panel).OfType<ScrollBar>().First();

        RightClick(scrollBar);
        var menu = scrollBar.ContextMenu!;
        menu.Opacity = 0;
        menu.PlacementTarget = scrollBar;
        menu.IsOpen = true;
        panel.HideSlide();
        Assert.True(panel.IsShown);

        menu.IsOpen = false;
        panel.HideSlide();
        Assert.False(panel.IsShown);
    });

    [Fact]
    public Task ToastKeepsItsPlaceInTheWindowWhileTheWindowMovesAndResizes() => host.Run(async () =>
    {
        var owner = new Window
        {
            Left = OffScreen, Top = OffScreen, Width = 800, Height = 600,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false
        };
        var toast = new ToastWindow();
        try
        {
            owner.Show();
            toast.Owner = owner;
            toast.Show("저장됨");
            await WindowHost.Settle();
            var place = PlaceInOwner();

            owner.Left += 300;
            owner.Top += 150;
            await WindowHost.Settle();
            Assert.Equal(place.X, PlaceInOwner().X, 1.0);
            Assert.Equal(place.Y, PlaceInOwner().Y, 1.0);

            owner.Width += 200;
            owner.Height += 100;
            await WindowHost.Settle();
            Assert.Equal(place.X + 100, PlaceInOwner().X, 1.0);
            Assert.Equal(place.Y + 100, PlaceInOwner().Y, 1.0);
        }
        finally
        {
            toast.Close();
            owner.Close();
        }

        Vector PlaceInOwner() => new(toast.Left - owner.Left, toast.Top - owner.Top);
    });

    private Task WithRecentPanel(Action<RecentWindow, MainViewModel> test) => host.Run(async () =>
    {
        using var vm = new MainViewModel(new MpvProcessService(), new AppSettings { RecentFiles = [RecentFile] });
        var panel = new RecentWindow { Left = OffScreen, Top = OffScreen, Height = 400, DataContext = vm };
        try
        {
            panel.ShowSlide();
            await WindowHost.Settle();
            test(panel, vm);
        }
        finally { panel.Close(); }
    });

    // WPF는 메뉴가 없는 자리의 우클릭에도 이 이벤트를 올린다. 인자 생성자가 공개돼 있지 않다.
    private static void RightClick(UIElement target) => target.RaiseEvent((RoutedEventArgs)Activator.CreateInstance(
        typeof(ContextMenuEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null, [target, true], null)!);

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in VisualDescendants(child)) yield return nested;
        }
    }
}
