using System;
using V12.Core;
using V12.Core.Input;
using V12.Core.Rendering;
using V12.Core.UI.Paper;

namespace V12.Paper;

/// <summary>
/// Engine-side Paper layout and input surface. It owns no Godot objects and
/// emits a backend-neutral PaperFrame after each step.
/// </summary>
public sealed class PaperUiSystem : IDisposable
{
    private readonly InputService _input;
    private readonly PaperCanvasRenderer _canvas;
    private readonly ProwlPaperRenderer _paper;
    private PaperInputHandler _inputHandler;
    private bool _disposed;

    public PaperUiSystem(InputService input, int width, int height, float dpi = 1f)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _dpi = Math.Clamp(dpi, 0.25f, 8f);
        PaperShaderAssets.EnsureRegistered();

        width = Math.Max(1, width);
        height = Math.Max(1, height);
        _logicalWidth = width;
        _logicalHeight = height;
        _canvas = new PaperCanvasRenderer();
        _canvas.SetViewport(Physical(width), Physical(height));
        _paper = new ProwlPaperRenderer(_canvas, width, height, _dpi);
        GameRoot.Instance?.Registry.RegisterOrReplace("IDockPanelMetrics", _paper);
        _inputHandler = new PaperInputHandler(input, _paper.PaperInstance);
        _input.RegisterHandler(_inputHandler);
    }

    public PaperCanvasRenderer Canvas => _canvas;
    public ProwlPaperRenderer Paper => _paper;
    public PaperFrame LastFrame => _paper.LastPaperFrame;

    private float _dpi = 1f;
    private int _logicalWidth = 1;
    private int _logicalHeight = 1;

    private int Physical(int logical) => Math.Max(1, (int)MathF.Round(logical * _dpi));

    public void Apply(UIFrame frame)
    {
        ThrowIfDisposed();
        _paper.ApplyUI(frame);
        _paper.step();
    }

    public void Resize(int width, int height, float dpi = 1f)
    {
        ThrowIfDisposed();
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        dpi = Math.Clamp(dpi, 0.25f, 8f);
        if (width == _logicalWidth && height == _logicalHeight
            && MathF.Abs(dpi - _dpi) < 0.001f)
            return;

        _logicalWidth = width;
        _logicalHeight = height;
        _dpi = dpi;

        // Build a fresh Paper surface at the new size; the old one baked its
        // layout dimensions at construction and would only stretch.
        _paper.ResizeSurface(width, height, dpi);

        // The input bridge holds the Paper instance it was built with.
        _input.UnregisterHandler(_inputHandler);
        _inputHandler = new PaperInputHandler(_input, _paper.PaperInstance);
        _input.RegisterHandler(_inputHandler);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _input.UnregisterHandler(_inputHandler);
        _paper.Resize(1, 1, 1f);
        _canvas.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PaperUiSystem));
    }
}
