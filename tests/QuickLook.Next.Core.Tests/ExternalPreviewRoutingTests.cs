using Xunit;

namespace QuickLook.Next.App;

public sealed class ExternalPreviewRoutingTests
{
    private static PreviewWindowSlot External(string path, bool pinned = false, bool foreground = false, long order = 1)
        => new(true, pinned, foreground, path, order, External: true);

    private static PreviewWindowSlot Explorer(string path) => new(true, false, true, path, 2);

    private static ExternalPreviewRequest Toggle(string path) => new(ExternalPreviewAction.Toggle, path);
    private static ExternalPreviewRequest Switch(string path) => new(ExternalPreviewAction.Switch, path);

    [Fact]
    public void Toggle_opens_hidden_slot_and_then_closes_pending_same_path_even_without_focus()
    {
        Assert.Equal(new ExternalPreviewRoute(0, ExternalPreviewOperation.Open),
            PreviewWindowRoutingPolicy.SelectExternal([default], Toggle("a")));
        Assert.Equal(new ExternalPreviewRoute(0, ExternalPreviewOperation.Close),
            PreviewWindowRoutingPolicy.SelectExternal([External("A")], Toggle("a")));
    }

    [Fact]
    public void Toggle_different_file_switches_existing_external_preview_without_touching_explorer()
        => Assert.Equal(new ExternalPreviewRoute(1, ExternalPreviewOperation.Switch),
            PreviewWindowRoutingPolicy.SelectExternal([Explorer("b"), External("a")], Toggle("b")));

    [Fact]
    public void Switch_never_opens_a_preview_or_changes_a_pinned_or_explorer_preview()
    {
        Assert.Equal(ExternalPreviewOperation.Ignore,
            PreviewWindowRoutingPolicy.SelectExternal([default, Explorer("b"), External("c", pinned: true)], Switch("d")).Operation);
        Assert.Equal(ExternalPreviewOperation.Ignore,
            PreviewWindowRoutingPolicy.SelectExternal([], Switch("d")).Operation);
        Assert.Equal(new ExternalPreviewRoute(1, ExternalPreviewOperation.Switch),
            PreviewWindowRoutingPolicy.SelectExternal([Explorer("b"), External("c")], Switch("d")));
        Assert.Equal(ExternalPreviewOperation.Ignore,
            PreviewWindowRoutingPolicy.SelectExternal([External("A")], Switch("a")).Operation);
    }

    [Fact]
    public void Toggle_respects_pin_and_capacity_and_does_not_take_over_explorer()
    {
        Assert.Equal(new ExternalPreviewRoute(2, ExternalPreviewOperation.Open),
            PreviewWindowRoutingPolicy.SelectExternal([Explorer("b"), External("a", pinned: true), default], Toggle("a")));
        Assert.Equal(new ExternalPreviewRoute(PreviewWindowRoutingPolicy.Create, ExternalPreviewOperation.Open),
            PreviewWindowRoutingPolicy.SelectExternal([Explorer("b")], Toggle("a")));
        Assert.Equal(new ExternalPreviewRoute(PreviewWindowRoutingPolicy.AtCapacity, ExternalPreviewOperation.Open),
            PreviewWindowRoutingPolicy.SelectExternal([Explorer("b"), External("a", pinned: true), External("c", pinned: true)], Toggle("d")));
    }

    [Fact]
    public void Explorer_open_switch_and_close_cannot_retarget_external_slots()
    {
        PreviewWindowSlot[] slots = [External("a", foreground: true), Explorer("b")];
        Assert.Equal(1, PreviewWindowRoutingPolicy.SelectOpen(slots, "a"));
        Assert.Equal(1, PreviewWindowRoutingPolicy.SelectTarget(slots, allowForegroundPinned: false, explorerOnly: true));
        Assert.Equal(PreviewWindowRoutingPolicy.Create, PreviewWindowRoutingPolicy.SelectOpen([External("a", pinned: true)], "a"));
        Assert.Equal(PreviewWindowRoutingPolicy.Ignore,
            PreviewWindowRoutingPolicy.SelectTarget([External("a")], allowForegroundPinned: false, explorerOnly: true));
    }

    [Fact]
    public void External_session_owns_in_window_navigation_and_never_activates_on_ipc_open_or_switch()
    {
        var session = new PreviewSession();
        PreviewSessionSnapshot first = session.Begin("a", PreviewNavigationSource.ExternalOpen);
        Assert.True(session.IsExternalOwned);
        Assert.False(session.ShouldActivateWindow(contentNeedsFocus: true));
        Assert.False(session.ShouldFocusContent());
        Assert.False(session.ShouldAcceptExplorerSwitch("b", previewVisible: true));
        PreviewSessionSnapshot second = session.Begin("b", PreviewNavigationSource.ExternalSwitch);
        Assert.False(session.IsCurrent(first));
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(session.ShouldActivateWindow(contentNeedsFocus: true));
        session.Begin("c", PreviewNavigationSource.WindowNavigation);
        Assert.True(session.IsExternalOwned);
        Assert.False(session.IsCurrent(second));
        session.BeginClose();
        session.Clear();
        session.CancelOperation();
        Assert.False(session.IsExternalOwned);
        Assert.False(session.IsCurrent(second));
        session.Begin("d", PreviewNavigationSource.ExplorerOpen);
        Assert.False(session.IsExternalOwned);
        Assert.True(session.ShouldActivateWindow(contentNeedsFocus: true));
        session.CancelOperation();
    }

    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, false)]
    public void Passive_external_preview_closes_on_real_focus_loss_only(bool activated, bool externalSession, bool wasActivated, bool expected)
        => Assert.Equal(expected, PreviewWindowPolicy.ShouldQueueDeactivationClose(activated, externalSession, wasActivated));
}
