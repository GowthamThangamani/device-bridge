using AgentBridge.Windows.Services;
using Xunit;

namespace AgentBridge.Windows.Tests;

public sealed class DesktopTextActionGuardTests
{
    [Fact]
    public void SuppressesAnAdjacentDuplicateInTheSameWindow()
    {
        var guard = new DesktopTextActionGuard();
        var window = CreateWindow(new IntPtr(10));
        guard.RecordExecuted(new DesktopAction(DesktopActionKind.Type, Text: "Hello World"), window);

        Assert.True(
            guard.ShouldSuppress(
                new DesktopAction(DesktopActionKind.Type, Text: "Hello World"),
                window));
    }

    [Fact]
    public void SuppressesAnOverlappingFragmentButAllowsNewText()
    {
        var guard = new DesktopTextActionGuard();
        var window = CreateWindow(new IntPtr(10));
        guard.RecordExecuted(new DesktopAction(DesktopActionKind.Type, Text: "Hello World"), window);

        Assert.True(
            guard.ShouldSuppress(
                new DesktopAction(DesktopActionKind.Type, Text: "lo World"),
                window));
        Assert.False(
            guard.ShouldSuppress(
                new DesktopAction(DesktopActionKind.Type, Text: " again"),
                window));
    }

    [Fact]
    public void AllowsTypingAfterAnotherActionOrInAnotherWindow()
    {
        var guard = new DesktopTextActionGuard();
        var window = CreateWindow(new IntPtr(10));
        var otherWindow = CreateWindow(new IntPtr(11));
        var text = new DesktopAction(DesktopActionKind.Type, Text: "Hello World");
        guard.RecordExecuted(text, window);

        Assert.False(guard.ShouldSuppress(text, otherWindow));

        guard.RecordExecuted(new DesktopAction(DesktopActionKind.Click), window);
        Assert.False(guard.ShouldSuppress(text, window));
    }

    [Fact]
    public void ParsesTheSupportedSaveShortcut()
    {
        var action = DesktopActionParser.Parse(
            """{"action":"press","key":"CTRL+S"}""",
            new DesktopCapture([], 0, 0, 800, 600));

        Assert.Equal(DesktopActionKind.Press, action.Kind);
        Assert.Equal("CTRL+S", action.Key);
    }

    [Theory]
    [InlineData("Save the document.", "*Untitled - Notepad")]
    [InlineData("Save the document.", "Save As")]
    public void DoesNotAcceptCompletionWhileSaveIsUnresolved(
        string instruction,
        string windowTitle)
    {
        Assert.True(DesktopSaveCompletionGuard.IsUnresolved(instruction, windowTitle));
    }

    [Theory]
    [InlineData("Open Notepad and type Hello World.", "*Untitled - Notepad")]
    [InlineData("Save the document.", "Hello World.txt - Notepad")]
    public void AcceptsCompletionWhenSaveIsNotPending(
        string instruction,
        string windowTitle)
    {
        Assert.False(DesktopSaveCompletionGuard.IsUnresolved(instruction, windowTitle));
    }

    private static ActiveWindowMetadata CreateWindow(IntPtr handle) =>
        new(
            "notepad",
            "Untitled - Notepad",
            123,
            handle,
            new WindowRectangle(0, 0, 800, 600));
}
