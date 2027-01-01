using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public enum DesktopActionKind
{
    Click,
    Type,
    Press,
    Scroll,
    Ask,
    Done
}

public sealed record DesktopAction(
    DesktopActionKind Kind,
    int? X = null,
    int? Y = null,
    string? Button = null,
    string? Text = null,
    string? Key = null,
    int? Delta = null,
    string? Question = null,
    string? Summary = null,
    string? Reason = null);

public sealed record DesktopPoint(int X, int Y);

public sealed class DesktopForegroundChangedException : InvalidOperationException
{
    public DesktopForegroundChangedException(string message)
        : base(message)
    {
    }
}

public static class DesktopActionParser
{
    private const int MaxOutputLength = 8_000;
    private const int MaxTextLength = 300;
    private const int MaxQuestionLength = 1_000;
    private const int MaxSummaryLength = 1_000;
    private const int MaxReasonLength = 500;
    private const int MaxScrollDelta = 1_200;

    public static DesktopAction Parse(string output, DesktopCapture capture)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(capture);
        if (output.Length == 0 || output.Length > MaxOutputLength)
        {
            throw new InvalidDataException("Luna returned an empty or oversized desktop action.");
        }

        using var document = JsonDocument.Parse(ExtractJson(output));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Luna's desktop action must be a JSON object.");
        }

        var actionName = RequiredString(root, "action", 20).ToLowerInvariant();
        var reason = OptionalString(root, "reason", MaxReasonLength);
        return actionName switch
        {
            "click" => ParseClick(root, capture, reason),
            "type" => ParseType(root, reason),
            "press" => ParsePress(root, reason),
            "scroll" => ParseScroll(root, capture, reason),
            "ask" => ParseQuestion(root),
            "done" => ParseCompletion(root),
            _ => throw new InvalidDataException("Luna returned an unsupported desktop action.")
        };
    }

    private static DesktopAction ParseClick(
        JsonElement root,
        DesktopCapture capture,
        string? reason)
    {
        EnsureProperties(root, "action", "x", "y", "button", "reason");
        var (x, y) = ReadCoordinates(root, capture);
        var button = RequiredString(root, "button", 10).ToLowerInvariant();
        if (button is not ("left" or "right"))
        {
            throw new InvalidDataException("Luna requested an unsupported mouse button.");
        }

        return new DesktopAction(DesktopActionKind.Click, x, y, Button: button, Reason: reason);
    }

    private static DesktopAction ParseType(JsonElement root, string? reason)
    {
        EnsureProperties(root, "action", "text", "reason");
        var text = RequiredString(root, "text", MaxTextLength);
        if (text.Length == 0 || text.Any(char.IsControl))
        {
            throw new InvalidDataException(
                "Luna's text action must contain 1-300 printable characters; use a separate key action for Enter.");
        }

        return new DesktopAction(DesktopActionKind.Type, Text: text, Reason: reason);
    }

    private static DesktopAction ParsePress(JsonElement root, string? reason)
    {
        EnsureProperties(root, "action", "key", "reason");
        var key = RequiredString(root, "key", 20).ToUpperInvariant();
        if (key is not (
            "ENTER" or "TAB" or "ESC" or "BACKSPACE" or "DELETE" or "CTRL+S" or
            "ARROWUP" or "ARROWDOWN" or "ARROWLEFT" or "ARROWRIGHT" or
            "HOME" or "END" or "PAGEUP" or "PAGEDOWN" or "SPACE"))
        {
            throw new InvalidDataException("Luna requested a key that Device Bridge does not allow.");
        }

        return new DesktopAction(DesktopActionKind.Press, Key: key, Reason: reason);
    }

    private static DesktopAction ParseScroll(
        JsonElement root,
        DesktopCapture capture,
        string? reason)
    {
        EnsureProperties(root, "action", "x", "y", "delta", "reason");
        var (x, y) = ReadCoordinates(root, capture);
        var delta = RequiredInt32(root, "delta");
        if (delta == 0 || delta < -MaxScrollDelta || delta > MaxScrollDelta)
        {
            throw new InvalidDataException("Luna requested an unsupported scroll distance.");
        }

        return new DesktopAction(DesktopActionKind.Scroll, x, y, Delta: delta, Reason: reason);
    }

    private static DesktopAction ParseQuestion(JsonElement root)
    {
        EnsureProperties(root, "action", "question");
        return new DesktopAction(
            DesktopActionKind.Ask,
            Question: RequiredString(root, "question", MaxQuestionLength));
    }

    private static DesktopAction ParseCompletion(JsonElement root)
    {
        EnsureProperties(root, "action", "summary");
        return new DesktopAction(
            DesktopActionKind.Done,
            Summary: RequiredString(root, "summary", MaxSummaryLength));
    }

    private static (int X, int Y) ReadCoordinates(JsonElement root, DesktopCapture capture)
    {
        var x = RequiredInt32(root, "x");
        var y = RequiredInt32(root, "y");
        if (x < 0 || x >= capture.Width || y < 0 || y >= capture.Height)
        {
            throw new InvalidDataException("Luna's coordinates are outside the attached screenshot.");
        }

        return (x, y);
    }

    private static void EnsureProperties(JsonElement root, params string[] allowedProperties)
    {
        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
            {
                throw new InvalidDataException("Luna's desktop action contains unexpected JSON fields.");
            }
        }
    }

    private static string RequiredString(JsonElement root, string name, int maximumLength)
    {
        if (!root.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()) ||
            value.GetString()!.Length > maximumLength)
        {
            throw new InvalidDataException($"Luna's desktop action is missing a valid '{name}' value.");
        }

        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement root, string name, int maximumLength)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.String ||
            (value.GetString()?.Length ?? 0) > maximumLength)
        {
            throw new InvalidDataException($"Luna's desktop action has an invalid '{name}' value.");
        }

        return value.GetString();
    }

    private static int RequiredInt32(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number))
        {
            throw new InvalidDataException($"Luna's desktop action is missing a valid '{name}' coordinate.");
        }

        return number;
    }

    private static string ExtractJson(string output)
    {
        var trimmed = output.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstLineEnd = trimmed.IndexOf('\n');
        if (firstLineEnd < 0 || !trimmed.EndsWith("```", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Luna's desktop action has an incomplete JSON code fence.");
        }

        var language = trimmed[3..firstLineEnd].Trim();
        if (language.Length > 0 && !language.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Luna's desktop action was not a JSON code block.");
        }

        return trimmed[(firstLineEnd + 1)..^3].Trim();
    }
}

public sealed class DesktopTextActionGuard
{
    private const int MinimumOverlapLength = 4;

    private string? _lastText;
    private IntPtr _lastWindowHandle;
    private bool _lastActionWasType;

    public bool ShouldSuppress(DesktopAction action, ActiveWindowMetadata target)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(target);
        if (action.Kind != DesktopActionKind.Type ||
            !_lastActionWasType ||
            _lastWindowHandle != target.WindowHandle ||
            string.IsNullOrWhiteSpace(_lastText) ||
            string.IsNullOrWhiteSpace(action.Text))
        {
            return false;
        }

        var previousText = _lastText.Trim();
        var nextText = action.Text.Trim();
        return string.Equals(previousText, nextText, StringComparison.OrdinalIgnoreCase) ||
            (previousText.Length >= MinimumOverlapLength &&
             nextText.Length >= MinimumOverlapLength &&
             (previousText.Contains(nextText, StringComparison.OrdinalIgnoreCase) ||
              nextText.Contains(previousText, StringComparison.OrdinalIgnoreCase)));
    }

    public void RecordExecuted(DesktopAction action, ActiveWindowMetadata target)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(target);

        _lastActionWasType = action.Kind == DesktopActionKind.Type;
        _lastText = _lastActionWasType ? action.Text : null;
        _lastWindowHandle = _lastActionWasType ? target.WindowHandle : IntPtr.Zero;
    }
}

public static class DesktopSaveCompletionGuard
{
    public static bool IsUnresolved(string instruction, string windowTitle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        ArgumentNullException.ThrowIfNull(windowTitle);
        return instruction.Contains("save", StringComparison.OrdinalIgnoreCase) &&
            (windowTitle.TrimStart().StartsWith('*') ||
             windowTitle.Contains("Save As", StringComparison.OrdinalIgnoreCase));
    }
}

public static class DesktopInputController
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseWheel = 0x0800;
    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;
    private const ushort VirtualKeyControl = 0x11;
    private const ushort VirtualKeyS = 0x53;

    private static readonly IReadOnlyDictionary<string, ushort> VirtualKeys =
        new Dictionary<string, ushort>(StringComparer.Ordinal)
        {
            ["ENTER"] = 0x0D,
            ["TAB"] = 0x09,
            ["ESC"] = 0x1B,
            ["BACKSPACE"] = 0x08,
            ["DELETE"] = 0x2E,
            ["ARROWUP"] = 0x26,
            ["ARROWDOWN"] = 0x28,
            ["ARROWLEFT"] = 0x25,
            ["ARROWRIGHT"] = 0x27,
            ["HOME"] = 0x24,
            ["END"] = 0x23,
            ["PAGEUP"] = 0x21,
            ["PAGEDOWN"] = 0x22,
            ["SPACE"] = 0x20
        };

    public static DesktopPoint GetCursorPosition()
    {
        Marshal.SetLastPInvokeError(0);
        if (!GetCursorPos(out var point))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "Windows could not read the mouse cursor position.");
        }

        return new DesktopPoint(point.X, point.Y);
    }

    public static void ValidateAction(
        DesktopAction action,
        DesktopCapture capture,
        ActiveWindowMetadata target)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(target);

        if (target.ProcessId == Environment.ProcessId &&
            action.Kind is (DesktopActionKind.Type or DesktopActionKind.Press))
        {
            throw new InvalidOperationException(
                "Device Bridge cannot receive text or key input. Open the target app from the Windows taskbar first.");
        }

        switch (action.Kind)
        {
            case DesktopActionKind.Click:
                _ = GetScreenPosition(action, capture, target, allowTaskbar: true);
                break;
            case DesktopActionKind.Scroll:
                _ = GetScreenPosition(action, capture, target, allowTaskbar: false);
                break;
        }
    }

    public static void Execute(
        DesktopAction action,
        DesktopCapture capture,
        ActiveWindowMetadata target)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(target);
        ValidateAction(action, capture, target);
        EnsureTargetStillMatches(target);

        switch (action.Kind)
        {
            case DesktopActionKind.Click:
                Click(action, capture, target);
                break;
            case DesktopActionKind.Type:
                TypeText(
                    action.Text ?? throw new InvalidDataException("Typed text is missing."),
                    target);
                break;
            case DesktopActionKind.Press:
                PressKey(
                    action.Key ?? throw new InvalidDataException("The requested key is missing."),
                    target);
                break;
            case DesktopActionKind.Scroll:
                Scroll(action, capture, target);
                break;
            default:
                throw new InvalidOperationException("Only approved input actions can be executed.");
        }
    }

    private static void Click(
        DesktopAction action,
        DesktopCapture capture,
        ActiveWindowMetadata target)
    {
        var (x, y) = GetScreenPosition(action, capture, target, allowTaskbar: true);
        if (!SetCursorPos(x, y))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "Windows could not move the mouse cursor.");
        }
        EnsureTargetStillMatches(target);

        var button = action.Button switch
        {
            "left" => (Down: MouseLeftDown, Up: MouseLeftUp),
            "right" => (Down: MouseRightDown, Up: MouseRightUp),
            _ => throw new InvalidDataException("The requested mouse button is not allowed.")
        };
        var inputs = new[]
        {
            MouseInput(button.Down),
            MouseInput(button.Up)
        };
        var inserted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (inserted != inputs.Length)
        {
            if (inserted > 0)
            {
                _ = SendInput(1, [MouseInput(button.Up)], Marshal.SizeOf<NativeInput>());
            }

            ThrowInputError(inserted, inputs.Length);
        }
    }

    private static void Scroll(
        DesktopAction action,
        DesktopCapture capture,
        ActiveWindowMetadata target)
    {
        var (x, y) = GetScreenPosition(action, capture, target, allowTaskbar: false);
        if (!SetCursorPos(x, y))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "Windows could not move the mouse cursor to the scroll target.");
        }
        EnsureTargetStillMatches(target);
        SendInputs([MouseInput(MouseWheel, unchecked((uint)(action.Delta ?? 0)))]);
    }

    private static (int X, int Y) GetScreenPosition(
        DesktopAction action,
        DesktopCapture capture,
        ActiveWindowMetadata target,
        bool allowTaskbar)
    {
        var x = checked(capture.VirtualScreenLeft + (action.X ?? 0));
        var y = checked(capture.VirtualScreenTop + (action.Y ?? 0));
        var onTaskbar = allowTaskbar && ActiveWindowMetadataProvider.IsPointOnTaskbar(x, y);
        var allowed = target.ProcessId == Environment.ProcessId
            ? onTaskbar
            : target.Bounds.Contains(x, y) || onTaskbar;
        if (!allowed)
        {
            var message = target.ProcessId == Environment.ProcessId
                ? "Only a Windows taskbar click is allowed while Device Bridge is foreground."
                : allowTaskbar
                    ? "The proposed mouse position is outside the active window and Windows taskbar."
                    : "The proposed mouse position is outside the active window.";
            throw new InvalidDataException(
                message);
        }

        return (x, y);
    }

    private static void TypeText(string text, ActiveWindowMetadata target)
    {
        if (text.Length == 0 || text.Any(char.IsControl))
        {
            throw new InvalidDataException("Typed text must be printable and non-empty.");
        }

        var inputs = new NativeInput[text.Length * 2];
        for (var index = 0; index < text.Length; index++)
        {
            var scanCode = text[index];
            inputs[index * 2] = UnicodeInput(scanCode, keyUp: false);
            inputs[index * 2 + 1] = UnicodeInput(scanCode, keyUp: true);
        }

        EnsureTargetStillMatches(target);
        SendInputs(inputs);
    }

    private static void PressKey(string key, ActiveWindowMetadata target)
    {
        if (key == "CTRL+S")
        {
            EnsureTargetStillMatches(target);
            PressSaveShortcut();
            return;
        }

        if (!VirtualKeys.TryGetValue(key, out var virtualKey))
        {
            throw new InvalidDataException("The requested key is not allowed.");
        }

        EnsureTargetStillMatches(target);
        SendInputs([
            KeyboardInput(virtualKey, keyUp: false),
            KeyboardInput(virtualKey, keyUp: true)
        ]);
    }

    private static void PressSaveShortcut()
    {
        var inputs = new[]
        {
            KeyboardInput(VirtualKeyControl, keyUp: false),
            KeyboardInput(VirtualKeyS, keyUp: false),
            KeyboardInput(VirtualKeyS, keyUp: true),
            KeyboardInput(VirtualKeyControl, keyUp: true)
        };
        var inserted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (inserted != inputs.Length)
        {
            var error = Marshal.GetLastPInvokeError();
            _ = SendInput(
                2,
                [
                    KeyboardInput(VirtualKeyS, keyUp: true),
                    KeyboardInput(VirtualKeyControl, keyUp: true)
                ],
                Marshal.SizeOf<NativeInput>());
            ThrowInputError(inserted, inputs.Length, error);
        }
    }

    private static void EnsureTargetStillMatches(ActiveWindowMetadata target)
    {
        if (!ActiveWindowMetadataProvider.IsSameForegroundWindow(target))
        {
            throw new DesktopForegroundChangedException(
                "The foreground window or its position changed; no desktop input was sent.");
        }
    }

    private static NativeInput MouseInput(uint flags, uint data = 0) =>
        new()
        {
            Type = InputMouse,
            Data = new InputUnion
            {
                Mouse = new NativeMouseInput
                {
                    MouseData = data,
                    Flags = flags
                }
            }
        };

    private static NativeInput KeyboardInput(ushort virtualKey, bool keyUp) =>
        new()
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new NativeKeyboardInput
                {
                    VirtualKey = virtualKey,
                    Flags = keyUp ? KeyUp : 0
                }
            }
        };

    private static NativeInput UnicodeInput(char character, bool keyUp) =>
        new()
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new NativeKeyboardInput
                {
                    ScanCode = character,
                    Flags = KeyUnicode | (keyUp ? KeyUp : 0)
                }
            }
        };

    private static void SendInputs(NativeInput[] inputs)
    {
        var inserted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (inserted != inputs.Length)
        {
            ThrowInputError(inserted, inputs.Length);
        }
    }

    private static void ThrowInputError(
        uint inserted,
        int expected,
        int? errorOverride = null)
    {
        var error = errorOverride ?? Marshal.GetLastPInvokeError();
        if (error != 0)
        {
            throw new Win32Exception(
                error,
                $"Windows sent {inserted} of {expected} requested input events.");
        }

        throw new InvalidOperationException(
            $"Windows sent {inserted} of {expected} requested input events.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, NativeInput[] inputs, int inputSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public NativeMouseInput Mouse;

        [FieldOffset(0)]
        public NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }
}
