using System;
using V12.Core.Input;
using PPaper = global::Prowl.PaperUI.Paper;
using PMouse = global::Prowl.PaperUI.PaperMouseBtn;
using PKey = global::Prowl.PaperUI.PaperKey;

namespace V12.Paper;

/// <summary>
/// Feeds V12 input events into a Paper instance. Paper stays backend-agnostic;
/// this bridge is the only place that knows how to translate pointer, wheel,
/// key and text state into Paper's immediate-mode input API.
/// </summary>
public sealed class PaperInputHandler : IInputHandler
{
    private readonly InputService _input;
    private readonly PPaper _paper;

    public PaperInputHandler(InputService input, PPaper paper)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
    }

    public PPaper Paper => _paper;

    public void OnInputEvent(V12.Core.Input.InputEvent evt)
    {
        if (evt is null)
            return;

        // Hover, focus and caret state live in Paper. Only events that actually
        // change Paper's input state need a UI step; raw gamepad axes are
        // published every frame and must not invalidate the whole UI.
        switch (evt.Type)
        {
            // Consumption is decided from this Paper instance's own state, not
            // the shared capture flags: a world-canvas UI can own the pointer in
            // the same frame without the screen layer swallowing its events.
            case InputEventType.PointerMove:
                _paper.SetPointerState(PMouse.Unknown, evt.Pointer.X, evt.Pointer.Y, false, true);
                global::V12.Core.GameRoot.Instance?.MarkUiDirty();
                if (_paper.WantsCapturePointer)
                    evt.Handled = true;
                break;

            case InputEventType.ButtonDown:
            case InputEventType.ButtonUp:
                bool down = evt.Type == InputEventType.ButtonDown;
                if (evt.Key is { } key)
                {
                    var paperKey = MapKey(key);
                    if (paperKey != PKey.Unknown)
                    {
                        _paper.SetKeyState(paperKey, down);
                        global::V12.Core.GameRoot.Instance?.MarkUiDirty();
                    }
                    if (_paper.WantsCaptureKeyboard || _paper.FocusedElementId != 0)
                        evt.Handled = true;
                }
                else
                {
                    // Gamepad buttons are published through the same event type
                    // but are not pointer input; never feed them to Paper's
                    // mouse state or invalidate the UI for them.
                    if (evt.PadButton.HasValue)
                        break;

                    var button = MapButton(evt.Button);
                    if (button != PMouse.Unknown)
                    {
                        _paper.SetPointerState(button, evt.Pointer.X, evt.Pointer.Y, down, false);
                        global::V12.Core.GameRoot.Instance?.MarkUiDirty();
                    }
                    if (_paper.WantsCapturePointer)
                        evt.Handled = true;
                }
                break;

            case InputEventType.Axis:
                if (string.Equals(evt.Name, "ui_wheel", StringComparison.OrdinalIgnoreCase))
                {
                    _paper.SetPointerWheel(evt.Value);
                    global::V12.Core.GameRoot.Instance?.MarkUiDirty();
                    if (_paper.WantsCapturePointer)
                        evt.Handled = true;
                }
                break;

            case InputEventType.Char:
            case InputEventType.Text:
                if (evt.Character != '\0')
                {
                    _paper.AddInputCharacter(evt.Character.ToString());
                    global::V12.Core.GameRoot.Instance?.MarkUiDirty();
                    if (_paper.WantsCaptureKeyboard || _paper.FocusedElementId != 0)
                        evt.Handled = true;
                }
                break;
        }

        UpdateCaptureState();
    }

    private void UpdateCaptureState()
    {
        try
        {
            _input.UiCapturesPointer = _paper.WantsCapturePointer;
            // Keyboard capture means a text-style control is editing. A merely
            // focused element (Paper focuses whatever was clicked, including the
            // viewport) must not freeze shortcut/key processing for the rest of
            // the session.
            _input.UiCapturesKeyboard = _paper.WantsCaptureKeyboard;
        }
        catch
        {
            // Paper is immediate-mode; a transient state read should not break input.
        }
    }

    private static PMouse MapButton(PointerButton button) => button switch
    {
        PointerButton.Left => PMouse.Left,
        PointerButton.Right => PMouse.Right,
        PointerButton.Middle => PMouse.Middle,
        PointerButton.Button4 => PMouse.Button4,
        PointerButton.Button5 => PMouse.Button5,
        _ => PMouse.Unknown,
    };

    private static PKey MapKey(InputKey key)
    {
        if (key >= InputKey.D0 && key <= InputKey.D9)
        {
            int digit = key - InputKey.D0;
            string name = digit == 0 ? "Num0" : "Num" + digit;
            return Enum.TryParse<PKey>(name, true, out var num) ? num : PKey.Unknown;
        }

        // Names are not identical across the two enums: the engine calls the
        // editing key Back, Paper calls it Backspace. Without this a focused
        // text field receives no Backspace at all.
        if (key == InputKey.Back)
            return PKey.Backspace;

        return Enum.TryParse<PKey>(key.ToString(), true, out var parsed)
            ? parsed
            : PKey.Unknown;
    }
}
