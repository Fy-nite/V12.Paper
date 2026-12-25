using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using V12.Core.Interfaces;
using V12.Core.Rendering;
using V12.Rendering;
using PQuill = global::Prowl.Quill;
using PVector = global::Prowl.Vector;
using POrigami = global::Prowl.OrigamiUI;
using PPal = V12.Core.UI.Paper.PaperPalette;
using PPaper = global::Prowl.PaperUI.Paper;

namespace V12.Core.UI.Paper
{
    public sealed class ProwlPaperRenderer : IUIRenderer, V12.Core.UI.Paper.IUiTypography, ICodeEditorService,
        V12.Core.UI.Paper.IDockPanelMetrics
    {
        public static bool UseProwlPaper { get; set; } = true;

        // One typographic base for every Paper widget and every Origami control.
        // Before this, labels/buttons used 12-13 * FontScale, text fields and
        // checkboxes ignored FontScale, and Origami dock tabs started at 16, so
        // the same screen mixed 12, 13, 15 and 20 px text. Keep these together.
        private const float BodyFontSize = 12f;
        private const float SmallFontSize = 10f;
        private const float TitleFontSize = 15f;

        private float _fontScale = 1f;

        /// <summary>Scales all Paper/Origami text without changing layout.</summary>
        public float FontScale
        {
            get => _fontScale;
            set
            {
                float scale = Math.Clamp(value, 0.5f, 6.5f);
                if (MathF.Abs(scale - _fontScale) < 0.001f) return;
                _fontScale = scale;
                ApplyOrigamiFont();
                V12.Core.GameRoot.Instance?.MarkRenderDirty();
            }
        }

        /// <summary>Keeps Origami controls (dock tabs, tables, dropdowns) on the
        /// same body size as Paper labels.</summary>
        private void ApplyOrigamiFont()
        {
            try
            {
                var theme = global::Prowl.OrigamiUI.Origami.Root;
                theme.Metrics.FontSize = BodyFontSize * _fontScale;
                theme.Metrics.FontSizeSmall = SmallFontSize * _fontScale;
                global::Prowl.OrigamiUI.Origami.SetTheme(theme);
            }
            catch { }
        }

        /// <summary>Moves the code editor caret to a line and scrolls it into view.</summary>
        public void RevealLine(int line, int column = 0)
        {
            _revealCodeLine = Math.Max(0, line - 1);
            _revealCodeColumn = Math.Max(0, column);
            V12.Core.GameRoot.Instance?.MarkRenderDirty();
        }

        private readonly PaperCanvasRenderer _canvasRenderer;
        private PPaper _paper;
        private UIFrame _lastFrame = new();
        private int _vpW = 1280, _vpH = 720;
        private float _dpi = 1f;
        /// <summary>Id offset used when emitting a foreign UI frame into a host's
        /// own Paper instance, so element ids never collide with host widget ids.</summary>
        private readonly long _idBase;

        /// <summary>When emitting into a host row, size a screen-space canvas to
        /// its content (stretch width, auto height) instead of the viewport.</summary>
        public bool AutoSizeScreenCanvas { get; set; }

        /// <summary>
        /// True when this renderer owns a world-canvas surface. Such a surface
        /// must never paint the global modal stack: modals are screen-space, and
        /// drawing them into a world texture both duplicates the dialog and
        /// overflows the small canvas surface. Set by
        /// <see cref="PaperWorldCanvasSystem"/>.
        /// </summary>
        internal bool IsWorldCanvasSurface { get; set; }

        /// <summary>Id of the screen-space canvas whose children are being emitted
        /// this frame (so their layout can hug content instead of stretching).</summary>
        private long _screenCanvasId;
        private readonly Dictionary<long, CodeEditorState> _codeEditors = new();
        private int _revealCodeLine = -1;
        private int _revealCodeColumn;
        private readonly Dictionary<long, object> _viewportTextures = new();
        private readonly Dictionary<long, PVector.Rect> _viewportRects = new();
        private readonly Dictionary<long, long> _viewportViewIds = new();
        private readonly Dictionary<long, PVector.Rect> _overlayViewportRects = new();
        private HashSet<long> _activeViewportIds = new();
        private HashSet<long> _previousViewportIds = new();
        private readonly Dictionary<long, OrigamiDockHost> _dockHosts = new();
        private readonly Dictionary<long, (float Width, float Height)> _dockPanelBodies = new();
        private readonly Dictionary<long, long> _fileDialogRequests = new();
        private readonly Dictionary<long, UINode> _pendingFileDialogs = new();
        private Dictionary<long, List<V12.Core.Rendering.UINode>> _byParent = new();
        private Prowl.Scribe.FontFile? _fallbackFont;
        private Prowl.Scribe.FontFile? _strongFont;
        private Prowl.Scribe.FontFile? _monoFont;
        private long _appliedFontVersion = long.MinValue;
        private readonly Dictionary<string, object?> _imageTextures = new(StringComparer.OrdinalIgnoreCase);
        private bool _stepFailureLogged;

        /// <summary>One live Origami code editor per CodeEditor element.</summary>
        private sealed class CodeEditorState
        {
            public readonly POrigami.CodeEditor Editor;
            public Action<string>? Changed;
            public Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?>? SessionFactory;
            public POrigami.CodeLanguage? SessionLanguage;
            public POrigami.CodeLanguage? BaseLanguage;

            public CodeEditorState(POrigami.CodeEditor editor) => Editor = editor;
        }

        private readonly Dictionary<long, Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?>>
            _codeSessionFactories = new();

        /// <summary>
        /// Attach compiler-backed features (diagnostics, completion, navigation)
        /// to one code editor element. The factory runs when Origami creates the
        /// document, so the session can read its text.
        /// </summary>
        public void SetLanguageSession(
            long elementId,
            Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?>? factory)
        {
            if (factory == null)
                _codeSessionFactories.Remove(elementId);
            else
                _codeSessionFactories[elementId] = factory;

            if (_codeEditors.TryGetValue(elementId, out var state))
            {
                state.SessionFactory = factory;
                state.SessionLanguage = null; // rebuilt on the next frame
            }

            V12.Core.GameRoot.Instance?.MarkRenderDirty();
        }

        /// <summary>
        /// The lexical language plus a compiler session. Triggers are C# shaped
        /// so completion and signature help open while typing.
        /// </summary>
        private sealed class SessionCodeLanguage : POrigami.CodeLanguage
        {
            private readonly POrigami.CodeLanguage _base;
            private readonly Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?> _factory;

            public SessionCodeLanguage(
                POrigami.CodeLanguage baseLanguage,
                Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?> factory)
            {
                _base = baseLanguage;
                _factory = factory;
            }

            public override string Name => _base.Name;
            public override POrigami.ICodeLexer? Lexer => _base.Lexer;
            public override string? LineComment => _base.LineComment;
            public override string? BlockCommentStart => _base.BlockCommentStart;
            public override string? BlockCommentEnd => _base.BlockCommentEnd;
            public override IReadOnlyList<(char Open, char Close)> Brackets => _base.Brackets;
            public override IReadOnlyList<(char Open, char Close)> AutoClosingPairs => _base.AutoClosingPairs;
            public override bool IsWordChar(char c) => _base.IsWordChar(c);
            public override bool IndentsNextLine(string lineBeforeCaret) => _base.IndentsNextLine(lineBeforeCaret);

            public override bool IsCompletionTrigger(char c)
                => c == '.' || c == ':' || char.IsLetterOrDigit(c) || _base.IsCompletionTrigger(c);

            public override bool IsSignatureHelpTrigger(char c)
                => c is '(' or ',' || _base.IsSignatureHelpTrigger(c);

            public override bool IsFormatOnTypeTrigger(char c) => _base.IsFormatOnTypeTrigger(c);

            public override POrigami.CodeLanguageSession? CreateSession(POrigami.CodeDocument document)
                => _factory(document);
        }

        /// <summary>
        /// Optional host hook for UI images/icons. The string is the node's
        /// <c>ImageSource</c> (usually a <c>v12://</c> URI); the result is CPU
        /// texture data, which this renderer wraps as a Paper texture. NovaV2
        /// points this at GodotTextureLoader, which already decodes SVG.
        /// </summary>
        public Func<string, TextureData?>? ImageDataProvider { get; set; }

        /// <summary>
        /// Optional tint-aware image hook. When set it takes precedence over
        /// <see cref="ImageDataProvider"/>; <c>tint</c> is "#rrggbb" or null.
        /// Monochrome icon sets use this so one asset can be drawn in any colour.
        /// </summary>
        public Func<string, string?, TextureData?>? TintedImageDataProvider { get; set; }

        /// <summary>
        /// Default atlas/layout budget for engine UI. The toolkit defaults are
        /// tuned for small demos: a 1024px atlas and a 256-entry text layout
        /// cache. A real editor or HUD exceeds both, which forces atlas growth
        /// and re-shapes text every rebuild. Give the atlas room up front and
        /// keep a layout cache larger than the number of text runs on screen.
        /// </summary>
        public static PQuill.FontAtlasSettings DefaultFontAtlasSettings() => new()
        {
            AtlasSize = 2048,
            MaxAtlasSize = 4096,
            ExpansionFactor = 2,
            AllowExpansion = true,
            UseLayoutCache = true,
            MaxLayoutCacheSize = 2048,
            AtlasPadding = 1,
        };

        /// <summary>
        /// Smaller budget for world-space canvases. They are usually small
        /// in-world panels, and every surface owns its own atlas, so the screen
        /// UI default would waste several MB per canvas.
        /// </summary>
        public static PQuill.FontAtlasSettings DefaultWorldCanvasFontAtlasSettings() => new()
        {
            AtlasSize = 1024,
            MaxAtlasSize = 2048,
            ExpansionFactor = 2,
            AllowExpansion = true,
            UseLayoutCache = true,
            MaxLayoutCacheSize = 512,
            AtlasPadding = 1,
        };

        public ProwlPaperRenderer(
            int viewportWidth = 1280,
            int viewportHeight = 720,
            float dpiScale = 1f,
            PQuill.FontAtlasSettings? fontAtlasSettings = null)
        {
            _vpW = viewportWidth; _vpH = viewportHeight; _dpi = dpiScale;
            _canvasRenderer = new PaperCanvasRenderer();
            SyncCanvasViewport();
            _paper = new PPaper(_canvasRenderer, _vpW, _vpH, fontAtlasSettings ?? DefaultFontAtlasSettings());
            TryAddFallbackFont(_paper);
            V12.Core.GameRoot.Log?.Information("[ProwlPaperRenderer] Paper {W}x{H} dpi={Dpi} ready", _vpW, _vpH, _dpi);
            V12.Core.GameRoot.Instance?.Registry.RegisterOrReplace("IUiTypography", this);
            V12.Core.GameRoot.Instance?.Registry.RegisterOrReplace("ICodeEditorService", this);
        }
        public ProwlPaperRenderer(
            PaperCanvasRenderer godotRenderer,
            int w = 1280,
            int h = 720,
            float dpi = 1f,
            PQuill.FontAtlasSettings? fontAtlasSettings = null)
        {
            _canvasRenderer = godotRenderer ?? throw new ArgumentNullException(nameof(godotRenderer));
            _vpW = w; _vpH = h; _dpi = dpi;
            SyncCanvasViewport();
            _paper = new PPaper(_canvasRenderer, w, h, fontAtlasSettings ?? DefaultFontAtlasSettings());
            TryAddFallbackFont(_paper);
            // The host builds the screen surface through this overload; without
            // this the typography service is absent and text-size settings are
            // silently ignored.
            V12.Core.GameRoot.Instance?.Registry.RegisterOrReplace("IUiTypography", this);
            V12.Core.GameRoot.Instance?.Registry.RegisterOrReplace("ICodeEditorService", this);
        }
        /// <summary>
        /// Renderer that emits <see cref="UIFrame"/> nodes into a Paper instance the
        /// host already owns (e.g. the editor chrome's Paper). It never drives a
        /// canvas itself: the host calls <see cref="Emit"/> between its own
        /// BeginFrame/EndFrame pair.
        /// </summary>
        private ProwlPaperRenderer(PPaper paper, int w, int h, float dpi, Prowl.Scribe.FontFile? font)
        {
            _canvasRenderer = null!;
            _paper = paper ?? throw new ArgumentNullException(nameof(paper));
            _vpW = w; _vpH = h; _dpi = dpi;
            _fallbackFont = font;
            // Keep ids away from the host widget ids (which start at 1 and grow).
            _idBase = 100_000_000;
        }

        /// <summary>Creates a frame emitter for a host-owned Paper instance.</summary>
        public static ProwlPaperRenderer CreateEmitter(PPaper paper, int w, int h, Prowl.Scribe.FontFile? font = null)
            => new(paper, w, h, 1f, font);

        /// <summary>Rebinds an emitter to the host's current Paper (it is recreated on resize).</summary>
        public void SetPaper(PPaper paper, int w, int h, Prowl.Scribe.FontFile? font = null)
        {
            if (paper != null) _paper = paper;
            _vpW = w; _vpH = h;
            if (font != null) _fallbackFont = font;
        }

        /// <summary>
        /// Recreates the Paper surface at a new logical size. Paper bakes its
        /// layout size at construction, so resizing the host window must build a
        /// new instance or the UI stays at the old design resolution and is
        /// stretched (soft text at fullscreen).
        /// </summary>
        public void ResizeSurface(int width, int height, float dpi = 1f)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            dpi = Math.Clamp(dpi, 0.25f, 8f);
            if (width == _vpW && height == _vpH
                && MathF.Abs(dpi - _dpi) < 0.001f) return;

            _vpW = width; _vpH = height; _dpi = dpi;
            SyncCanvasViewport();

            var paper = new PPaper(_canvasRenderer, width, height, DefaultFontAtlasSettings());
            if (_fallbackFont != null)
                paper.AddFallbackFont(_fallbackFont);
            if (_strongFont != null && !ReferenceEquals(_strongFont, _fallbackFont))
                paper.AddFallbackFont(_strongFont);

            _paper = paper;
            _appliedFontVersion = -1;
            V12.Core.GameRoot.Log?.Information(
                "[ProwlPaperRenderer] Paper resized {W}x{H} @ {Dpi}x", width, height, dpi);
        }

        /// <summary>
        /// The canvas viewport is the physical framebuffer: design units times
        /// the dpi. Quill rasterizes text at that ratio, which is what keeps UI
        /// text sharp at scales other than 1.
        /// </summary>
        private void SyncCanvasViewport()
        {
            if (_canvasRenderer == null) return;
            _canvasRenderer.SetViewport(
                Math.Max(1, (int)MathF.Round(_vpW * _dpi)),
                Math.Max(1, (int)MathF.Round(_vpH * _dpi)));
        }

        /// <summary>Emits a captured UI frame into the current Paper instance.</summary>
        public void Emit(UIFrame frame)
        {
            _lastFrame = frame ?? new UIFrame();
            if (!UseProwlPaper || _lastFrame.Nodes.Count == 0) return;
            BuildPaperTree(_lastFrame);
        }

        private void TryAddFallbackFont(PPaper paper)
        {
            // Android has no desktop font directories, and a headless/exported
            // build cannot rely on EnumerateSystemFonts. Ship one embedded font
            // so Paper can lay out text on every platform.
            var assembly = typeof(ProwlPaperRenderer).Assembly;
            foreach (string resource in assembly.GetManifestResourceNames())
            {
                if (!resource.EndsWith("OpenSans-Regular.ttf", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var stream = assembly.GetManifestResourceStream(resource);
                    if (stream is null)
                        continue;

                    using var memory = new System.IO.MemoryStream();
                    stream.CopyTo(memory);
                    var embedded = new Prowl.Scribe.FontFile(memory.ToArray());
                    paper.AddFallbackFont(embedded);
                    _fallbackFont = embedded;
                    Console.WriteLine($"[ProwlPaperRenderer] Embedded fallback font loaded {resource}");
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ProwlPaperRenderer] Embedded fallback font failed: {ex.Message}");
                }
            }

            string[] candidates = new[] {
                @"C:\Windows\Fonts\segoeui.ttf",
                @"C:\Windows\Fontsrial.ttf",
                @"C:\Windows\Fonts\calibri.ttf",
                @"/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                @"/usr/share/fonts/TTF/DejaVuSans.ttf",
            };
            foreach(var path in candidates)
            {
                try
                {
                    if (System.IO.File.Exists(path))
                    {
                        var ff = new Prowl.Scribe.FontFile(path);
                        paper.AddFallbackFont(ff);
                        _fallbackFont = ff;
                        Console.WriteLine($"[ProwlPaperRenderer] Fallback font loaded {path}");
                        V12.Core.GameRoot.Log?.Information("[ProwlPaperRenderer] Fallback font loaded {Path}", path);
                        return;
                    }
                } catch (Exception ex) { V12.Core.GameRoot.Log?.Debug(ex, "[ProwlPaperRenderer] font load failed {Path}", path); }
            }
            try
            {
                var fonts = paper.EnumerateSystemFonts()?.ToList();
                Console.WriteLine($"[ProwlPaperRenderer] system fonts: {fonts?.Count ?? 0}");
                if (fonts != null && fonts.Count > 0)
                {
                    object? picked = null;
                    foreach(var f in fonts)
                    {
                        var s = f.ToString() ?? "";
                        if (s.IndexOf("Segoe", StringComparison.OrdinalIgnoreCase)>=0 || s.IndexOf("Arial", StringComparison.OrdinalIgnoreCase)>=0)
                        { picked = f; break; }
                    }
                    picked ??= fonts[0];
                    try{ paper.AddFallbackFont((dynamic)picked); _fallbackFont = picked as Prowl.Scribe.FontFile; V12.Core.GameRoot.Log?.Information("[ProwlPaperRenderer] Fallback via EnumerateSystemFonts {Font}", picked); }catch{}
                    return;
                }
            } catch (Exception ex)
            {
                Console.WriteLine($"[ProwlPaperRenderer] font enumeration failed: {ex.Message}");
            }

            Console.WriteLine("[ProwlPaperRenderer] no fallback font found");
        }

        /// <summary>
        /// Applies a pak-selected font when the registered <see cref="IUIFontSource"/>
        /// changes. The source is optional; a host that never registers one keeps
        /// the built-in fallback.
        /// </summary>
        private void SyncFontSource()
        {
            var source = V12.Core.GameRoot.Instance?.Registry.Get<IUIFontSource>();
            if (source == null || source.Version == _appliedFontVersion)
                return;

            _appliedFontVersion = source.Version;
            try
            {
                Prowl.Scribe.FontFile? font = null;
                if (source.FontBytes is { Length: > 0 } bytes)
                {
                    font = new Prowl.Scribe.FontFile(bytes);
                }
                else if (!string.IsNullOrWhiteSpace(source.FontPath))
                {
                    string resolved = V12.Core.V12AssetResolver.ResolveGlobal(source.FontPath);
                    if (File.Exists(resolved))
                        font = new Prowl.Scribe.FontFile(File.ReadAllBytes(resolved));
                }

                Prowl.Scribe.FontFile? strong = null;
                if (source.StrongFontBytes is { Length: > 0 } strongBytes)
                {
                    strong = new Prowl.Scribe.FontFile(strongBytes);
                }
                else if (!string.IsNullOrWhiteSpace(source.StrongFontPath))
                {
                    string resolvedStrong = V12.Core.V12AssetResolver.ResolveGlobal(source.StrongFontPath);
                    if (File.Exists(resolvedStrong))
                        strong = new Prowl.Scribe.FontFile(File.ReadAllBytes(resolvedStrong));
                }

                Prowl.Scribe.FontFile? mono = null;
                if (source.MonoFontBytes is { Length: > 0 } monoBytes)
                {
                    mono = new Prowl.Scribe.FontFile(monoBytes);
                }
                else if (!string.IsNullOrWhiteSpace(source.MonoFontPath))
                {
                    string resolvedMono = V12.Core.V12AssetResolver.ResolveGlobal(source.MonoFontPath);
                    if (File.Exists(resolvedMono))
                        mono = new Prowl.Scribe.FontFile(File.ReadAllBytes(resolvedMono));
                }

                if (font != null)
                {
                    _fallbackFont = font;
                    _strongFont = strong ?? font;
                    _monoFont = mono ?? font;
                    _paper.AddFallbackFont(font);
                    if (strong != null)
                        _paper.AddFallbackFont(strong);
                    if (mono != null && !ReferenceEquals(mono, font))
                        _paper.AddFallbackFont(mono);

                    // Origami draws its own chrome text (tabs, tables, docks).
                    // Keep it on the same face as the component renderer.
                    try
                    {
                        var root = global::Prowl.OrigamiUI.Origami.Root;
                        root.Font = font;
                        root.FontMedium = _strongFont;
                        root.FontSemiBold = _strongFont;
                        root.FontBold = _strongFont;
                        root.FontMono = _monoFont ?? font;
                        // Mutate the live root theme; calling SetTheme here would
                        // re-publish whatever Root held at this moment and can
                        // discard a palette installed by the pak.
                    }
                    catch { }

                    V12.Core.GameRoot.Log?.Information(
                        "[ProwlPaperRenderer] UI font applied from '{Path}' (mono '{Mono}')",
                        source.FontPath ?? "<bytes>",
                        source.MonoFontPath ?? "<ui>");
                }
            }
            catch (Exception ex)
            {
                V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] UI font '{Path}' failed", source.FontPath ?? "<bytes>");
            }
        }

        private object? LoadImageTexture(string source, string? tint = null)
        {
            if (string.IsNullOrWhiteSpace(source))
                return null;

            string key = string.IsNullOrWhiteSpace(tint) ? source : source + "|" + tint;
            if (_imageTextures.TryGetValue(key, out var cached))
                return cached;

            object? texture = null;
            try
            {
                var data = TintedImageDataProvider != null
                    ? TintedImageDataProvider(source, string.IsNullOrWhiteSpace(tint) ? null : tint)
                    : ImageDataProvider?.Invoke(source);
                if (data != null)
                    texture = PaperCanvasRenderer.CreateTexture(data);
            }
            catch (Exception ex)
            {
                V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] UI image '{Source}' failed", source);
            }

            _imageTextures[key] = texture;
            return texture;
        }

        public PaperFrame LastPaperFrame => _canvasRenderer.LastFrame;
        public PPaper PaperInstance => _paper;
        public Prowl.Scribe.FontFile? FallbackFont => _fallbackFont;

        /// <summary>
        /// Optional host hook that supplies a renderer-native texture for a
        /// viewport element id (typically a <c>SubViewport</c>'s
        /// <c>ViewportTexture</c>). When it returns null the renderer falls back
        /// to an opaque placeholder so a host without 3D still lays out.
        /// </summary>
        public Func<long, object?>? ViewportTextureProvider { get; set; }

        /// <summary>
        /// Optional host hook invoked when the UI lays out the game-view pane,
        /// so the host can resize its render target to the pane rect.
        /// </summary>
        public Action<long, PVector.Rect>? ViewportRectSink { get; set; }

        /// <summary>Called when a viewport node disappears from the UI frame.</summary>
        public Action<long>? ViewportReleaseSink { get; set; }

        public object? GetViewportTexture(long id) => ViewportTextureProvider?.Invoke(id) ?? ViewportTexture(id);
        public void SetViewportRectOverride(long id, PVector.Rect rect)
        {
            // Overlay widgets (the studio's game-view panel) are not UINode
            // viewports, but the producer still needs their rect to size the
            // view target. Record it for PaperFrame.Viewports as well.
            _overlayViewportRects[id] = rect;
            ViewportRectSink?.Invoke(id, rect);
        }
        private object ViewportTexture(long id)
        {
            if (!_viewportTextures.TryGetValue(id, out var texture))
            {
                texture = new object();
                _viewportTextures[id] = texture;
            }
            return texture;
        }
        public Action<PPaper>? UIOverlay { get; set; }
        public void ApplyUI(UIFrame frame){ if(!UseProwlPaper) return; _lastFrame = frame ?? new UIFrame(); }
        public void step()
        {
            if(!UseProwlPaper || _lastFrame==null) return;
            try
            {
                SyncFontSource();
                _canvasRenderer.BeginFrame();
                _paper.BeginFrame(1f/60f, _dpi);
                global::Prowl.OrigamiUI.Origami.BeginFrame(_paper, 1f/60f);
                _activeViewportIds.Clear();
                BuildPaperTree(_lastFrame);
                foreach (var id in _previousViewportIds)
                    if (!_activeViewportIds.Contains(id))
                    {
                        _viewportRects.Remove(id);
                        _viewportViewIds.Remove(id);
                        ViewportReleaseSink?.Invoke(id);
                    }
                (_previousViewportIds, _activeViewportIds) = (_activeViewportIds, _previousViewportIds);
                UIOverlay?.Invoke(_paper);
                // Origami.EndFrame draws the modal stack itself (FileDialog,
                // confirm/message prompts). A world-canvas surface must skip it
                // while a modal is open: the modal is screen-space and belongs
                // to the screen renderer, not this canvas texture.
                if (!IsWorldCanvasSurface || !global::Prowl.OrigamiUI.Modal.IsOpen)
                    global::Prowl.OrigamiUI.Origami.EndFrame(_paper);
                // EndFrame has processed Escape and any completion clicks, so
                // reconcile a dialog the modal stack dropped without calling
                // FileDialog.Close itself.
                DrainDismissedFileDialogs();
                _paper.EndFrame();

                // Publish laid-out viewport rects for renderers that consume the
                // PaperFrame directly and build their viewport render targets
                // from these.
                var lastFrame = _canvasRenderer.LastFrame;
                if (lastFrame != null)
                {
                    lastFrame.Viewports.Clear();
                    var published = new HashSet<long>();
                    foreach (var kv in _viewportRects)
                    {
                        published.Add(kv.Key);
                        lastFrame.Viewports.Add(new PaperViewportInfo
                        {
                            Id = kv.Key,
                            ViewId = _viewportViewIds.TryGetValue(kv.Key, out var viewId) ? viewId : kv.Key,
                            Rect = new System.Numerics.Vector4(
                                (float)kv.Value.Min.X, (float)kv.Value.Min.Y,
                                (float)kv.Value.Size.X, (float)kv.Value.Size.Y),
                            Texture = _viewportTextures.TryGetValue(kv.Key, out var texture) ? texture : null,
                        });
                    }

                    foreach (var kv in _overlayViewportRects)
                    {
                        if (!published.Add(kv.Key)) continue;
                        lastFrame.Viewports.Add(new PaperViewportInfo
                        {
                            Id = kv.Key,
                            ViewId = kv.Key,
                            Rect = new System.Numerics.Vector4(
                                (float)kv.Value.Min.X, (float)kv.Value.Min.Y,
                                (float)kv.Value.Size.X, (float)kv.Value.Size.Y),
                            Texture = _viewportTextures.TryGetValue(kv.Key, out var overlayTexture) ? overlayTexture : null,
                        });
                    }
                }

                _stepFailureLogged = false;
            }
            catch(Exception ex)
            {
                if (!_stepFailureLogged)
                {
                    _stepFailureLogged = true;
                    Console.WriteLine($"[ProwlPaperRenderer] step failed: {ex}");
                    V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] step");
                }
            }

            // World-space canvases step their own independent surfaces from the
            // same captured frame (pointer state was fed by the host beforehand).
            if (_worldCanvases != null)
            {
                try { _worldCanvases.Update(_lastFrame, null); }
                catch (Exception ex) { V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] world canvases"); }
            }
        }
        public void Resize(int w,int h,float dpi=1f){ _vpW=w; _vpH=h; _dpi=Math.Clamp(dpi,0.25f,8f); SyncCanvasViewport();}

        public int ViewportWidth => _vpW;
        public int ViewportHeight => _vpH;

        private void BuildPaperTree(UIFrame frame)
        {
            var byParent = frame.Nodes.GroupBy(n=>n.ParentId).ToDictionary(g=>g.Key, g=>g.ToList());
            _byParent = byParent;

            // A tool that owns the window (the editor shell) paints its own floor.
            // Without it every gap between widgets shows the host clear, which is
            // what made the editor read as a light shell on a dark palette.
            if (V12.Core.GameRoot.Instance?.Registry
                    .Get<V12.Core.UI.Paper.IUiBackdrop>() is { Enabled: true })
            {
                _paper.Box("paperbackdrop", 0x5eed, 0)
                    .Width(_vpW)
                    .Height(_vpH)
                    .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                    .Position(0, 0)
                    .BackgroundColor(PPal.Canvas)
                    .IsNotInteractable();
            }

            if(!byParent.TryGetValue(0,out var roots)||roots.Count==0) return;
            foreach(var root in roots){
                // World-space canvases render into their own surfaces via
                // PaperWorldCanvasSystem; keep their widgets out of the screen overlay.
                // WorldCanvasesExternal covers hosts (NovaV2) where a separate UI
                // source owns them.
                if ((_worldCanvases != null || WorldCanvasesExternal) &&
                    root.Kind == UIWidgetKind.Canvas && !root.ScreenSpace)
                    continue;
                // The engine path treats a canvas as a grouping node: the dock/UI
                // widget inside draws itself. A hosted chrome row needs the canvas
                // box itself so the anchor/content sizing applies. An overlay
                // canvas always emits its own box, even when the host is using
                // flow rows for ordinary screen canvases.
                if (root.Kind == UIWidgetKind.Canvas &&
                    (AutoSizeScreenCanvas || (root.ScreenSpace && root.Overlay)))
                {
                    BuildNode(root, byParent, 0);
                    continue;
                }
                if(byParent.TryGetValue(root.Id, out var children))
                    foreach(var c in children) BuildNode(c, byParent, 0);
            }
        }

        /// <summary>Emit a dock panel's element children into the current Paper scope.</summary>
        internal void EmitDockPanelBody(OrigamiDockPanel panel, long elementId, float width, float height)
        {
            // Tab pages size their own content (the mixer scales its strips to
            // the dock height). Keep the last laid-out body size queryable so a
            // page can read the live height instead of baking a fixed guess.
            if (width > 0f && height > 0f)
                _dockPanelBodies[elementId] = (width, height);

            using (_paper.Box($"dockbody#{elementId}", unchecked((int)(elementId & 0x7fffffff)), 0)
                       .LayoutType(global::Prowl.PaperUI.LayoutType.Column)
                       .Width(_paper.Stretch()).Height(_paper.Stretch()).Clip()
                       .BackgroundColor(PPal.Panel)
                       .JustifyContent(global::Prowl.PaperUI.LayoutJustification.Start)
                       .AlignItems(global::Prowl.PaperUI.LayoutAlignment.Stretch)
                       .Enter())
            {
                if (_byParent.TryGetValue(elementId, out var kids))
                    foreach (var c in kids) BuildNode(c, _byParent, 0);
            }
        }

        public bool TryGetPanelBodySize(long panelElementId, out float width, out float height)
        {
            if (_dockPanelBodies.TryGetValue(panelElementId, out var size))
            {
                width = size.Width;
                height = size.Height;
                return true;
            }

            width = 0f;
            height = 0f;
            return false;
        }

        internal void NotifyDockPanelClosed(long elementId)
        {
            foreach (var host in _dockHosts.Values) host.Forget(elementId);
        }

        /// <summary>
        /// Emits an Origami file dialog for a <see cref="UIWidgetKind.FileDialog"/>
        /// node. Overlay mode pushes the static dialog's modal once per request
        /// id; inline mode draws the browser inside the node's own rect.
        /// </summary>
        private void BuildFileDialog(UINode node, string idStr, int pid)
        {
            // A world canvas has no screen to open a modal on. If the component
            // lives in one, draw the browser into that canvas instead of pushing
            // a screen modal that the world surface would also paint.
            if (node.DialogInline || IsWorldCanvasSurface)
            {
                float w = node.Width > 0f ? node.Width
                    : IsWorldCanvasSurface ? _vpW : 640f;
                float h = node.Height > 0f ? node.Height
                    : IsWorldCanvasSurface ? _vpH : 420f;
                var box = _paper.Box(idStr, pid, 0)
                    .Width(_paper.Pixels(w))
                    .Height(_paper.Pixels(h))
                    .Clip();
                using (box.Enter())
                {
                    var config = MakeFileDialogConfig(node, inline: true);
                    global::Prowl.OrigamiUI.FileDialog.DrawEmbedded(
                        _paper, $"fd_{idStr}", w, h, node.StartPath, config);
                }
                return;
            }

            if (!_fileDialogRequests.TryGetValue(node.Id, out var last))
                last = -1;
            if (node.DialogRequestId == 0 || node.DialogRequestId == last)
                return;

            _fileDialogRequests[node.Id] = node.DialogRequestId;
            if (node.DialogCancel)
            {
                if (global::Prowl.OrigamiUI.FileDialog.IsOpen)
                    global::Prowl.OrigamiUI.FileDialog.Close();
                return;
            }

            // Origami keeps one dialog. If another request replaced it while we
            // were not looking, close the previous one first so its component
            // still receives its cancel and the old modal leaves the stack.
            if (global::Prowl.OrigamiUI.FileDialog.IsOpen)
                global::Prowl.OrigamiUI.FileDialog.Close();

            var mode = (global::Prowl.OrigamiUI.FileDialogMode)
                Math.Clamp(node.DialogMode, 0, 2);

            // The modal calls this once on choose and once on cancel (null).
            void OnDone(string? path)
            {
                _pendingFileDialogs.Remove(node.Id);
                try { node.OnDialogResult?.Invoke(path); } catch { }
            }

            _pendingFileDialogs[node.Id] = node;
            // Origami resolves the start path with Path.GetFullPath, which
            // throws on null/empty, and its own fallback is Desktop, which is
            // empty on Android. Validate the path here and always hand it a
            // directory that exists.
            static bool Usable(string? path)
                => !string.IsNullOrWhiteSpace(path)
                   && System.IO.Directory.Exists(path);

            string startPath = node.StartPath;
            if (!Usable(startPath))
                startPath = System.Environment.GetFolderPath(
                    System.Environment.SpecialFolder.UserProfile);
            if (!Usable(startPath))
                startPath = System.AppContext.BaseDirectory;
            if (!Usable(startPath))
                startPath = System.IO.Directory.GetCurrentDirectory();
            if (!Usable(startPath))
                startPath = System.IO.Path.GetTempPath();
            if (!Usable(startPath))
                startPath = "/";

            global::Prowl.OrigamiUI.FileDialog.Open(
                mode,
                OnDone,
                startPath,
                node.Filters.Count > 0 ? node.Filters.ToArray() : null,
                node.FilterLabels.Count > 0 ? node.FilterLabels.ToArray() : null,
                MakeFileDialogConfig(node, inline: false));
        }

        /// <summary>
        /// The dialog was dismissed without going through <c>FileDialog.Close</c>
        /// (Escape removes the modal from the stack directly). Close it so the
        /// owning component receives the cancel callback instead of believing
        /// the dialog is still open.
        /// </summary>
        private void DrainDismissedFileDialogs()
        {
            if (_pendingFileDialogs.Count == 0) return;
            if (global::Prowl.OrigamiUI.Modal.IsOpen) return;
            if (!global::Prowl.OrigamiUI.FileDialog.IsOpen) return;
            global::Prowl.OrigamiUI.FileDialog.Close();
        }

        private static global::Prowl.OrigamiUI.FileDialogConfig MakeFileDialogConfig(UINode node, bool inline)
        {
            var config = new global::Prowl.OrigamiUI.FileDialogConfig();

            if (inline)
            {
                // The embedded browser has no completion callback of its own;
                // OnFileOpened is its only result sink.
                config.OnFileOpened = path =>
                {
                    try { node.OnDialogResult?.Invoke(path); } catch { }
                };
            }

            config.GetDrives = () =>
            {
                try
                {
                    return System.IO.DriveInfo.GetDrives()
                        .Where(d => d.IsReady)
                        .Select(d =>
                        {
                            string label = d.Name.TrimEnd('\\', '/');
                            if (string.IsNullOrEmpty(label)) label = d.RootDirectory.FullName;
                            return (label, d.RootDirectory.FullName);
                        })
                        .ToArray();
                }
                catch
                {
                    return Array.Empty<(string, string)>();
                }
            };

            return config;
        }

        private bool _dockThemeReady;

        /// <summary>
        /// Origami's default dock chrome is light. The editor chrome is a dark
        /// tool surface, so install the graphite/brass theme from inside the
        /// renderer, where it shares the exact Origami assembly the dock uses.
        /// </summary>
        private void EnsureDarkDockTheme()
        {
            if (_dockThemeReady) return;
            _dockThemeReady = true;

            try
            {
                var theme = global::Prowl.OrigamiUI.Origami.Root;

                theme.Neutral = Ramp("0F1012", "151619", "1B1D21", "22252A", "2A2D32", "34383E", "3E434A");
                theme.Primary = Ramp("4A3A22", "5C4829", "705733", "856A3C", "9C7E4A", "B08F58", "C2A36B");
                theme.Amber = Ramp("4A3A22", "5C4829", "705733", "856A3C", "9C7E4A", "B08F58", "C2A36B");
                theme.Blue = Ramp("1F303A", "29414E", "335264", "3D647A", "4B7A93", "5C92AE", "73B7DC");
                theme.Red = Ramp("3A2222", "4C2A2A", "603333", "783D3D", "944949", "B05A5A", "C97B72");
                theme.Green = Ramp("1F3024", "29402F", "33523B", "3D6448", "4B7A58", "5C926A", "8FA98A");
                theme.Ink = Ramp("5C5F66", "73777F", "96938B", "B8B4AB", "D0CCC3", "E6E3DC", "F2EFE8");

                theme.Glass = HexColor("1B1D21");
                theme.Popover = HexColor("1B1D21");
                theme.BorderSoft = HexColor("2A2D32");
                theme.BorderStrong = HexColor("3A3E45");
                theme.Shadow = HexColor("000000");

                theme.Metrics.Rounding = 2f;
                theme.Metrics.ContainerRounding = 2f;
                theme.Metrics.SmallRounding = 1f;
                theme.Metrics.RowHeight = 24f;
                theme.Metrics.HeaderHeight = 28f;
                theme.Metrics.TabBarHeight = 28f;
                theme.Metrics.SplitterSize = 3f;
                theme.Metrics.DockPadding = 4f;
                theme.Metrics.AutoHideScrollbars = true;
                theme.Metrics.WindowOpacity = 1f;
                theme.Metrics.BlurDockedWindows = false;
                theme.Metrics.WindowBackdropBlur = 0f;
                theme.Metrics.HighlightFocusedPanel = false;

                global::Prowl.OrigamiUI.Origami.SetTheme(theme);
            }
            catch (Exception ex)
            {
                V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] dark dock theme failed");
            }
        }

        private static System.Drawing.Color HexColor(string hex)
        {
            return System.Drawing.Color.FromArgb(
                255,
                Convert.ToByte(hex.Substring(0, 2), 16),
                Convert.ToByte(hex.Substring(2, 2), 16),
                Convert.ToByte(hex.Substring(4, 2), 16));
        }

        private static global::Prowl.OrigamiUI.OrigamiRamp Ramp(
            string c100, string c200, string c300, string c400,
            string c500, string c600, string c700)
        {
            return new global::Prowl.OrigamiUI.OrigamiRamp
            {
                C100 = HexColor(c100),
                C200 = HexColor(c200),
                C300 = HexColor(c300),
                C400 = HexColor(c400),
                C500 = HexColor(c500),
                C600 = HexColor(c600),
                C700 = HexColor(c700),
            };
        }

        private void BuildDockSpace(UINode node, Dictionary<long,List<UINode>> byParent)
        {
            EnsureDarkDockTheme();
            if (!_dockHosts.TryGetValue(node.Id, out var host))
            {
                host = new OrigamiDockHost(this, node.Id);
                _dockHosts[node.Id] = host;
            }

            var panels = byParent.TryGetValue(node.Id, out var kids)
                ? kids.Where(k => k.Kind == UIWidgetKind.DockPanel).ToList()
                : new List<UINode>();

            host.Sync(panels, node.ActiveTab);

            float w = (node.Width > 0 ? node.Width : _vpW)
                      - node.DockPadding * 2f - node.InsetLeft - node.InsetRight;
            float h = (node.Height > 0 ? node.Height : _vpH)
                      - node.DockPadding * 2f - node.InsetTop - node.InsetBottom;
            float x = node.DockPadding + node.InsetLeft;
            float y = node.DockPadding + node.InsetTop;

            // Dock panel bodies are transparent by design (they host arbitrary
            // content), so paint the dock floor first. Without this the 3D sky
            // shows through every empty panel and the whole editor reads light.
            // The floor also acts as the dock's coordinate origin: Origami draws
            // in dock-local space, so nesting it keeps pointer hit-testing
            // aligned with the inset chrome instead of the top-left corner.
            var floor = _paper.Box($"dockbg{node.Id}", unchecked((int)(node.Id & 0x7fffffff) ^ 0x4d2), 0)
                .Width(w)
                .Height(h)
                .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                .Position(x, y)
                .BackgroundColor(PPal.Canvas)
                .Clip();

            using (floor.Enter())
            {
                host.Draw(_paper, 0f, 0f, w, h);
            }
        }
        private void BuildNode(UINode node, Dictionary<long,List<UINode>> byParent,int depth){
            if(depth>64) return;
            string idStr = _idBase == 0 ? node.Id.ToString() : $"wui_{node.Id}";
            int pid=(int)((node.Id + _idBase) & 0x7fffffff);
            global::Prowl.PaperUI.ElementBuilder el;
            // Debug: ensure Paper state is valid
            // Console.WriteLine($"BuildNode {node.Kind} {node.Name}");
            switch(node.Kind){
                case UIWidgetKind.Canvas:
                {
                    el = _paper.Box(idStr, pid, 0);
                    // A screen-space shell owns the whole screen; give it the
                    // canvas tone so transparent dock/panel bodies do not reveal
                    // the 3D sky behind the editor.
                    if (node.ScreenSpace && !node.Overlay)
                        el.BackgroundColor(PPal.Canvas).Rounded(1f);
                    // A display-only canvas must not compete for the pointer. An
                    // overlay canvas is a viewport-sized box, so without this a
                    // decorative crosshair swallows every click before gameplay
                    // input handlers see it.
                    if (!node.Interactive)
                        el.IsNotInteractable();
                    if (node.ScreenSpace)
                    {
                        _screenCanvasId = node.Id;
                        el.LayoutType(global::Prowl.PaperUI.LayoutType.Column);
                        if (AutoSizeScreenCanvas && !node.Overlay)
                        {
                            // Hosted as a shell row: hug the content's height.
                            el.Width(_paper.Stretch()).Height(_paper.Auto)
                              .AlignItems(global::Prowl.PaperUI.LayoutAlignment.Start);
                        }
                        else
                        {
                            // Overlay canvas: a definite viewport-sized box (Stretch
                            // alone collapses at the Paper root), anchors place content.
                            el.Width(_paper.Pixels(_vpW)).Height(_paper.Pixels(_vpH))
                              .AlignItems(node.AnchorX <= 0.01f
                                  ? global::Prowl.PaperUI.LayoutAlignment.Start
                                  : node.AnchorX >= 0.99f
                                      ? global::Prowl.PaperUI.LayoutAlignment.End
                                      : global::Prowl.PaperUI.LayoutAlignment.Center)
                              .JustifyContent(node.AnchorY <= 0.01f
                                  ? global::Prowl.PaperUI.LayoutJustification.Start
                                  : node.AnchorY >= 0.99f
                                      ? global::Prowl.PaperUI.LayoutJustification.End
                                      : global::Prowl.PaperUI.LayoutJustification.Center);

                            if (node.Overlay)
                            {
                                // Take the box out of the root flow so it cannot
                                // push other canvases, and put it on Paper's
                                // overlay layer. Priority breaks ties between
                                // overlays (crosshair above an overlay HUD).
                                el.PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                                  .Position(0f, 0f)
                                  .Layer(global::Prowl.PaperUI.Layer.Overlay + node.Layer);
                            }
                        }
                    }
                    else
                    {
                        if (node.Width > 0) el.Width(node.Width); else el.Width(_paper.Auto);
                        if (node.Height > 0) el.Height(node.Height); else el.Height(_paper.Auto);
                    }
                    break;
                }
                case UIWidgetKind.Label:
                {
                    el=_paper.Box(idStr,pid,0).Width(_paper.Auto).Height(_paper.Auto);
                    // Flat labels are plain text (status strips); the default stays
                    // a raised chip for game HUDs.
                    if (!node.Flat)
                        el.BackgroundColor(PPal.Raised).Rounded(4f).Padding(4);
                    else if (node.Padding > 0)
                        el.Padding(node.Padding);

                    var ink = node.StyleHint switch
                    {
                        "muted" => PPal.Muted,
                        "accent" => PPal.Accent,
                        "danger" => PPal.Danger,
                        _ => PPal.Text,
                    };
                    float size = node.FontSize > 0 ? node.FontSize
                        : node.StyleHint == "title" ? TitleFontSize : BodyFontSize;
                    var face = node.StyleHint is "title" or "strong"
                        ? _strongFont ?? _fallbackFont
                        : _fallbackFont;
                    try { el.Text(node.Text ?? node.Name ?? "", face).FontSize(size * _fontScale).TextColor(ink); } catch {}
                    if (node.PreferredWidth > 0f) el.Width(_paper.Pixels(node.PreferredWidth));
                    else if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    break;
                }
                case UIWidgetKind.Button:
                {
                    float buttonWidth = node.PreferredWidth > 0f ? node.PreferredWidth : node.Width;
                    float buttonHeight = node.PreferredHeight > 0f ? node.PreferredHeight : node.Height;
                    bool flatButton = string.Equals(node.StyleHint, "flat", StringComparison.OrdinalIgnoreCase);
                    bool selectedButton = string.Equals(node.StyleHint, "selected", StringComparison.OrdinalIgnoreCase);
                    bool ghostButton = string.Equals(node.StyleHint, "ghost", StringComparison.OrdinalIgnoreCase);
                    var buttonBg = ghostButton
                        ? new PVector.Color(0f, 0f, 0f, 0f)
                        : selectedButton ? PPal.Selected : flatButton ? PPal.Panel : PPal.Accent;
                    var buttonFg = ghostButton || flatButton || selectedButton ? PPal.Text : PPal.OnAccent;

                    el = _paper.Box(idStr, pid, 0)
                        .Width(buttonWidth > 0f ? _paper.Pixels(buttonWidth) : _paper.Auto)
                        .Height(buttonHeight > 0f ? _paper.Pixels(buttonHeight) : _paper.Auto)
                        .BackgroundColor(buttonBg)
                        .Rounded(selectedButton ? 2f : flatButton || ghostButton ? 1f : 3f)
                        .JustifyContent(flatButton || selectedButton || ghostButton
                            ? global::Prowl.PaperUI.LayoutJustification.Start
                            : global::Prowl.PaperUI.LayoutJustification.Center)
                        .AlignItems(global::Prowl.PaperUI.LayoutAlignment.Center)
                        .OnClick(_ => node.OnClick?.Invoke());

                    // Text is drawn from the top of the content box. On a fixed
                    // height button that reads as low/high; pad the top so the
                    // label sits on the optical centre line.
                    float buttonFontSize = BodyFontSize * _fontScale;
                    float topPad = buttonHeight > 0f
                        ? MathF.Max(0f, (buttonHeight - buttonFontSize) * 0.5f - 1f)
                        : 2f;
                    el.PaddingLeft(ghostButton ? 2f : flatButton || selectedButton ? 4f : 8f)
                      .PaddingRight(ghostButton ? 2f : 4f)
                      .PaddingTop(topPad)
                      .PaddingBottom(buttonHeight > 0f ? 0f : 2f);

                    // Extruded ("shadowblip") button: a hard, unblurred shadow
                    // in a darkened tone of the face peeks out below the box as
                    // the side wall, and while held the face sinks by the wall
                    // height so the button reads as pressed-in. Opt-in via
                    // ButtonComponent.ExtrusionDepth; default accent style only.
                    // The click handler above is untouched, so an extruded
                    // button clicks exactly like a flat one.
                    bool extrudable = !flatButton && !selectedButton && !ghostButton;
                    float extrusion = extrudable
                        ? Math.Clamp(node.ExtrusionDepth, 0f, 24f) * _fontScale
                        : 0f;
                    if (extrusion > 0.01f)
                    {
                        bool held = PressedButtons.TryGetValue(node.Id, out bool isHeld) && isHeld;
                        float press = _paper.AnimateFloat(
                            held ? extrusion : 0f, 18f, $"btnpress{node.Id}", pid);
                        var wall = new PVector.Color(
                            buttonBg.R * 0.55f, buttonBg.G * 0.55f, buttonBg.B * 0.62f, 1f);
                        el.BoxShadow(0f, extrusion - press, 0f, 0f, wall)
                          .TranslateY(press)
                          .OnPress(_ => PressedButtons[node.Id] = true)
                          .OnRelease(_ => PressedButtons[node.Id] = false);
                    }
                    if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    if (node.FlexibleHeight > 0f) el.Height(_paper.Stretch());
                    try
                    {
                        var buttonFace = !flatButton && !selectedButton && !ghostButton
                            ? _strongFont ?? _fallbackFont
                            : _fallbackFont;
                        el.Text(node.Text ?? node.Name ?? "Button", buttonFace)
                          .FontSize(buttonFontSize)
                          .TextColor(buttonFg)
                          .Alignment(flatButton || selectedButton || ghostButton
                              ? global::Prowl.PaperUI.TextAlignment.Left
                              : global::Prowl.PaperUI.TextAlignment.Center);
                    }
                    catch { }
                    break;
                }
                case UIWidgetKind.TextInput:
                {
                    float fieldWidth = node.PreferredWidth > 0f ? node.PreferredWidth : node.Width;
                    el = _paper.Box(idStr, pid, 0)
                        .Width(fieldWidth > 0f ? _paper.Pixels(fieldWidth) : _paper.Auto)
                        .Height(node.PreferredHeight > 0f ? _paper.Pixels(node.PreferredHeight) : _paper.Auto)
                        .BackgroundColor(PPal.Canvas)
                        .Rounded(4f)
                        // Keep the content box at least one line tall: the
                        // renderer scissors text to the padded rect, so a fat
                        // padding clips the descenders of the field value.
                        .Padding(4f * _fontScale)
                        .BorderWidth(1f)
                        .BorderColor(PPal.Border)
                        .FontSize(BodyFontSize * _fontScale);

                    var settings = new global::Prowl.PaperUI.ElementBuilder.TextInputSettings
                    {
                        Font = _fallbackFont!,
                        TextColor = PPal.Text,
                        Placeholder = node.Placeholder ?? "",
                        PlaceholderColor = PPal.Muted,
                        // A single click selects the whole value, so the next
                        // keystroke replaces it instead of appending.
                        SelectAllOnFocus = true,
                    };

                    try
                    {
                        el.TextField(node.Text ?? "", settings, value =>
                        {
                            try { node.OnTextChanged?.Invoke(value); } catch { }
                        });
                    }
                    catch
                    {
                        try { el.Text(node.Text ?? node.Placeholder ?? "", _fallbackFont!).FontSize(BodyFontSize * _fontScale).TextColor(PPal.Text); } catch { }
                    }

                    // Focus state lets a host freeze its modelâ†’field mirror
                    // while someone is typing (backspace, partial numbers).
                    try
                    {
                        el.OnFocusChange(e => node.OnInputFocusChanged?.Invoke(e.IsFocused));
                    }
                    catch { }
                    if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    break;
                }
                case UIWidgetKind.CodeEditor:
                {
                    // Origami's real code editor widget: lexical highlighting,
                    // line numbers, folding, find bar, completion plumbing and
                    // its own input handling. One instance per element so the
                    // document, undo stack and caret survive across frames.
                    if (!_codeEditors.TryGetValue(node.Id, out var code))
                    {
                        code = new CodeEditorState(new POrigami.CodeEditor
                        {
                            Language = V12.Core.UI.V12CodeLanguages.ForId(node.Language),
                        });
                        code.Editor.TextChanged += _ => code.Changed?.Invoke(code.Editor.Text);
                        _codeEditors[node.Id] = code;
                    }

                    code.Changed = node.OnTextChanged;

                    var baseLanguage = V12.Core.UI.V12CodeLanguages.ForId(node.Language);
                    Func<POrigami.CodeDocument, POrigami.CodeLanguageSession?>? sessionFactory =
                        _codeSessionFactories.TryGetValue(node.Id, out var factory) ? factory : null;

                    if (sessionFactory != null)
                    {
                        if (code.SessionLanguage == null
                            || !ReferenceEquals(code.SessionFactory, sessionFactory)
                            || !ReferenceEquals(code.BaseLanguage, baseLanguage))
                        {
                            code.SessionFactory = sessionFactory;
                            code.BaseLanguage = baseLanguage;
                            code.SessionLanguage = new SessionCodeLanguage(baseLanguage, sessionFactory);
                            code.Editor.Language = code.SessionLanguage;
                        }
                    }
                    else
                    {
                        code.SessionFactory = null;
                        code.SessionLanguage = null;
                        code.BaseLanguage = baseLanguage;
                        if (!ReferenceEquals(code.Editor.Language, baseLanguage))
                            code.Editor.Language = baseLanguage;
                    }

                    string codeText = node.Text ?? "";
                    if (!string.Equals(code.Editor.Text, codeText, StringComparison.Ordinal))
                        code.Editor.Text = codeText;

                    code.Editor.Options.ReadOnly = node.ReadOnly;
                    code.Editor.Options.FontSize = MathF.Max(8f, 12f * _fontScale);
                    if (_monoFont != null)
                        code.Editor.Options.Font = _monoFont;
                    if (node.TabSize > 0)
                        code.Editor.Options.TabSize = node.TabSize;

                    if (_revealCodeLine >= 0)
                    {
                        code.Editor.SetCaret(new POrigami.TextPosition(_revealCodeLine, _revealCodeColumn));
                        _revealCodeLine = -1;
                        _revealCodeColumn = 0;
                    }

                    el = _paper.Box(idStr, pid, 0)
                        .Width(_paper.Stretch())
                        .Height(_paper.Stretch())
                        .BackgroundColor(PPal.Canvas)
                        .Clip();

                    using (el.Enter())
                    {
                        POrigami.Origami
                            .CodeEditor(_paper, $"{idStr}_code", code.Editor)
                            .Size(_paper.Stretch(), _paper.Stretch())
                            .Show();
                    }
                    break;
                }
                case UIWidgetKind.HLayout:
                    el=_paper.Box(idStr,pid,0).LayoutType(global::Prowl.PaperUI.LayoutType.Row).Gap(node.Spacing)
                        .JustifyContent(string.Equals(node.Anchor, "center", StringComparison.OrdinalIgnoreCase)
                            ? global::Prowl.PaperUI.LayoutJustification.Center
                            : global::Prowl.PaperUI.LayoutJustification.Start);
                    if (node.Padding > 0) el.Padding(node.Padding);
                    el.AlignItems(string.Equals(node.Anchor, "stretch", StringComparison.OrdinalIgnoreCase)
                        ? global::Prowl.PaperUI.LayoutAlignment.Stretch
                        : global::Prowl.PaperUI.LayoutAlignment.Center);
                    if (node.PreferredWidth > 0f) el.Width(_paper.Pixels(node.PreferredWidth));
                    else if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    else el.Width(_paper.Auto);
                    if (node.PreferredHeight > 0f) el.Height(_paper.Pixels(node.PreferredHeight));
                    else if (node.FlexibleHeight > 0f) el.Height(_paper.Stretch());
                    else el.Height(_paper.Auto);
                    if (MathF.Abs(node.TranslateY) > 0.01f) el.TranslateY(node.TranslateY);
                    break;
                case UIWidgetKind.VLayout:
                    el=_paper.Box(idStr,pid,0).LayoutType(global::Prowl.PaperUI.LayoutType.Column).Gap(node.Spacing)
                        .JustifyContent(string.Equals(node.Anchor, "center", StringComparison.OrdinalIgnoreCase)
                            ? global::Prowl.PaperUI.LayoutJustification.Center
                            : global::Prowl.PaperUI.LayoutJustification.Start);
                    if (node.Padding > 0) el.Padding(node.Padding);
                    if (string.Equals(node.Anchor, "center", StringComparison.OrdinalIgnoreCase))
                        el.AlignItems(global::Prowl.PaperUI.LayoutAlignment.Center);
                    if (node.PreferredWidth > 0f) el.Width(_paper.Pixels(node.PreferredWidth));
                    else if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    else if (_screenCanvasId != 0 && node.ParentId == _screenCanvasId) el.Width(_paper.Auto);
                    else el.Width(_paper.Auto);
                    if (node.PreferredHeight > 0f) el.Height(_paper.Pixels(node.PreferredHeight));
                    else if (node.FlexibleHeight > 0f) el.Height(_paper.Stretch());
                    else el.Height(_paper.Auto);
                    // A tab page sits in the tabs' auto-height column: stretch height
                    // collapses it to 0, which would overlap the next sibling.
                    if (node.TabIndex >= 0)
                        el.Width(_paper.Stretch()).Height(_paper.Auto);
                    if (MathF.Abs(node.TranslateY) > 0.01f) el.TranslateY(node.TranslateY);
                    break;
                case UIWidgetKind.Rect:
                    // An explicit size is honoured; otherwise the box hugs its
                    // content, which is what makes a Rect usable as a card
                    // behind a layout column. An anchored rect is a screen
                    // region (menu bar, toolbar, status strip): it leaves the
                    // flow and spans the viewport at that edge.
                    el=_paper.Box(idStr,pid,0).BackgroundColor(ParseColor(node.Color, PPal.Raised))
                        .Rounded(node.CornerRadius > 0f ? node.CornerRadius : 0f)
                        .BorderWidth(node.BorderWidth)
                        .BorderColor(node.BorderWidth > 0f ? ParseColor(node.BorderColor, PPal.Border) : new PVector.Color(0f, 0f, 0f, 0f))
                        .OnClick(_ => node.OnClick?.Invoke());

                    // Free drag, for panels that implement drag-and-drop
                    // (hierarchy reparenting). Paper only reports a drag once
                    // the pointer has moved past its own threshold, so a plain
                    // click still lands as a click.
                    if (node.OnDragStart != null)
                        el.OnDragStart(e => node.OnDragStart(e.PointerPosition.X, e.PointerPosition.Y));
                    if (node.OnDragging != null)
                        el.OnDragging(e => node.OnDragging(e.PointerPosition.X, e.PointerPosition.Y));
                    if (node.OnDragEnd != null)
                        el.OnDragEnd(e => node.OnDragEnd(e.PointerPosition.X, e.PointerPosition.Y));
                    if (!string.IsNullOrEmpty(node.Anchor))
                    {
                        float aw = node.Width > 0 ? node.Width : _vpW;
                        float ah = node.Height > 0 ? node.Height : _vpH;
                        float ax = 0f, ay = 0f;
                        switch (node.Anchor)
                        {
                            case "bottom": ay = _vpH - ah; break;
                            case "center": ax = (_vpW - aw) * 0.5f; ay = (_vpH - ah) * 0.5f; break;
                            case "right": ax = _vpW - aw; break;
                            case "fill": ax = 0f; ay = 0f; break;
                        }
                        el.PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                          .Position(ax, ay)
                          .Width(aw)
                          .Height(ah)
                          // Screen strips belong over the dock, which draws itself
                          // on the overlay layer.
                          .Layer(global::Prowl.PaperUI.Layer.Overlay + 1);
                    }
                    else
                    {
                        if (node.Absolute)
                        {
                            el.PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                              .Position(node.OffsetX, node.OffsetY)
                              // Popovers must sit above dock content and the
                              // menu catcher.
                              .Layer(global::Prowl.PaperUI.Layer.Overlay + 20);
                        }

                        float rw = node.Width > 0f ? node.Width : node.PreferredWidth;
                        float rh = node.Height > 0f ? node.Height : node.PreferredHeight;
                        el.Width(rw > 0f ? _paper.Pixels(rw) : _paper.Auto);
                        el.Height(rh > 0f ? _paper.Pixels(rh) : _paper.Auto);
                        if (rw <= 0f && node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                        if (rh <= 0f && node.FlexibleHeight > 0f) el.Height(_paper.Stretch());
                    }
                    break;
                case UIWidgetKind.AxisGizmo:
                {
                    // Fills its parent so the draw callback knows the viewport
                    // rect; the cross itself sits in the top-right corner.
                    el = _paper.Box(idStr, pid, 0)
                        .Width(_paper.Stretch())
                        .Height(_paper.Stretch())
                        .BackgroundColor(new PVector.Color(0f, 0f, 0f, 0f))
                        .IsNotInteractable();
                    _paper.Draw((canvas, rect) => DrawAxisGizmo(canvas, rect, node));
                    break;
                }
                case UIWidgetKind.PieMenu:
                {
                    // The sectors are painted by a draw callback on top of an
                    // empty box; labels stay ordinary sibling elements, so the
                    // pie never owns text or hit targets beyond its own slices.
                    el = _paper.Box(idStr, pid, 0)
                        .BackgroundColor(new PVector.Color(0f, 0f, 0f, 0f));
                    if (node.Absolute)
                    {
                        el.PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                          .Position(node.OffsetX, node.OffsetY)
                          .Layer(global::Prowl.PaperUI.Layer.Overlay + 20);
                    }
                    el.Width(node.Width > 0f ? _paper.Pixels(node.Width) : _paper.Stretch())
                      .Height(node.Height > 0f ? _paper.Pixels(node.Height) : _paper.Stretch());
                    if (node.OnSelected != null)
                    {
                        el.OnClick(e =>
                        {
                            int slice = HitTestPie(node, e.NormalizedPosition.X, e.NormalizedPosition.Y);
                            if (slice >= 0)
                            {
                                try { node.OnSelected?.Invoke(slice); } catch { }
                            }
                        });
                    }
                    else
                    {
                        el.IsNotInteractable();
                    }
                    _paper.Draw((canvas, rect) => DrawPieMenu(canvas, rect, node));
                    break;
                }
                case UIWidgetKind.ProgressBar:
                    el=_paper.Box(idStr,pid,0).Width(_paper.Auto).Height(_paper.Auto).BackgroundColor(PPal.Canvas).Rounded(4f).Padding(2);
                    break;
                case UIWidgetKind.Slider:
                {
                    // Click sets the value from the pointer's X; dragging moves
                    // it relative to the grab point, so a knob drag (rather than
                    // a track click) never jumps. Drawn as a track, an accent
                    // fill and a round knob.
                    float sliderWidth = node.PreferredWidth > 0f ? node.PreferredWidth
                        : node.Width > 0f ? node.Width : 180f;
                    float range = node.Max - node.Min;
                    float t = range > 0f
                        ? Math.Clamp((node.Value - node.Min) / range, 0f, 1f)
                        : 0f;
                    float trackW = MathF.Max(24f, sliderWidth);
                    float ss = _fontScale;
                    el = _paper.Box(idStr, pid, 0)
                        .Width(trackW).Height(18f * ss)
                        .BackgroundColor(new PVector.Color(0f, 0f, 0f, 0f))
                        .OnClick(e =>
                        {
                            if (range <= 0f) return;
                            float nt = Math.Clamp(e.NormalizedPosition.X, 0f, 1f);
                            node.Value = node.Min + nt * range;
                            try { node.OnValueChanged?.Invoke(node.Value); } catch { }
                        })
                        .OnDragStart(_ => SliderDragStart[node.Id] = node.Value)
                        .OnDragging(e =>
                        {
                            if (range <= 0f) return;
                            if (!SliderDragStart.TryGetValue(node.Id, out float startValue))
                                startValue = node.Value;
                            float nt = Math.Clamp(
                                (startValue - node.Min) / range + e.ScreenTotalDelta.X / trackW,
                                0f, 1f);
                            node.Value = node.Min + nt * range;
                            try { node.OnValueChanged?.Invoke(node.Value); } catch { }
                        })
                        .OnDragEnd(e => SliderDragStart.TryRemove(node.Id, out _));
                    using (el.Enter())
                    {
                        _paper.Box($"{idStr}_track", pid ^ 0x51, 0)
                            .Width(trackW).Height(4f * ss)
                            .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                            .Position(0f, 7f * ss)
                            .BackgroundColor(PPal.Border).Rounded(2f * ss);
                        _paper.Box($"{idStr}_fill", pid ^ 0x52, 0)
                            .Width(MathF.Max(2f * ss, trackW * t)).Height(4f * ss)
                            .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                            .Position(0f, 7f * ss)
                            .BackgroundColor(PPal.Accent).Rounded(2f * ss);
                        _paper.Box($"{idStr}_knob", pid ^ 0x53, 0)
                            .Width(12f * ss).Height(12f * ss)
                            .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                            .Position(Math.Clamp(trackW * t - 6f * ss, 0f, MathF.Max(0f, trackW - 12f * ss)), 3f * ss)
                            .BackgroundColor(PPal.Accent).Rounded(6f * ss);
                    }
                    break;
                }
                case UIWidgetKind.Toggle:
                case UIWidgetKind.Checkbox:
                {
                    float s = _fontScale;
                    float boxSize = 14f * s;
                    bool hasLabel = !string.IsNullOrWhiteSpace(node.Text);
                    el = _paper.Box(idStr, pid, 0)
                        .Width(_paper.Auto).Height(18f * s)
                        .Padding(hasLabel ? 20f * s : 2f, 1f * s, 2f, 1f * s)
                        .BackgroundColor(new PVector.Color(0f, 0f, 0f, 0f))
                        .OnClick(_ =>
                        {
                            node.Bool = !node.Bool;
                            try { node.OnToggled?.Invoke(node.Bool); } catch { }
                        });
                    if (hasLabel)
                        try { el.Text(node.Text!, _fallbackFont).FontSize(BodyFontSize * s).TextColor(PPal.Text); } catch { }
                    using (el.Enter())
                    {
                        _paper.Box($"{idStr}_box", pid ^ 0x61, 0)
                            .Width(boxSize).Height(boxSize)
                            .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                            .Position(2f * s, 2f * s)
                            .BackgroundColor(PPal.Canvas)
                            .Rounded(3f)
                            .BorderWidth(1f)
                            .BorderColor(node.Bool ? PPal.Accent : PPal.Border);
                        if (node.Bool)
                        {
                            _paper.Box($"{idStr}_fill", pid ^ 0x62, 0)
                                .Width(8f * s).Height(8f * s)
                                .PositionType(global::Prowl.PaperUI.PositionType.SelfDirected)
                                .Position(5f * s, 5f * s)
                                .BackgroundColor(PPal.Accent).Rounded(1f);
                        }
                    }
                    break;
                }
                case UIWidgetKind.Scroll:
                    el=_paper.Box(idStr,pid,0)
                        .LayoutType(global::Prowl.PaperUI.LayoutType.Column)
                        .Gap(node.Spacing)
                        .Clip()
                        .OnScroll(e => node.OnScroll?.Invoke(e.Delta));
                    if (node.Padding > 0) el.Padding(node.Padding);
                    if (node.PreferredWidth > 0f) el.Width(_paper.Pixels(node.PreferredWidth));
                    else if (node.FlexibleWidth > 0f) el.Width(_paper.Stretch());
                    else el.Width(_paper.Auto);
                    if (node.PreferredHeight > 0f) el.Height(_paper.Pixels(node.PreferredHeight));
                    else if (node.FlexibleHeight > 0f) el.Height(_paper.Stretch());
                    else el.Height(_paper.Auto);
                    if (node.ShowScrollBar)
                        _paper.Draw((canvas, rect) => DrawScrollBar(canvas, rect, node));
                    break;
                case UIWidgetKind.Splitter:
                    el=_paper.Box(idStr,pid,0).LayoutType(node.Vertical?global::Prowl.PaperUI.LayoutType.Column:global::Prowl.PaperUI.LayoutType.Row).Gap(node.Spacing);
                    break;
                case UIWidgetKind.Tree:
                {
                    el = _paper.Box(idStr, pid, 0)
                        .LayoutType(global::Prowl.PaperUI.LayoutType.Column)
                        .Gap(1f)
                        .Width(_paper.Stretch())
                        .Height(_paper.Auto);
                    if (node.Tree != null)
                    {
                        int rowIndex = 0;
                        void EmitRow(V12.Components.UI.TreeItem item, int depth)
                        {
                            if (!item.Visible) return;
                            string text = new string(' ', depth * 2) + item.Label;
                            _paper.Box($"{idStr}_row{rowIndex}", pid ^ (rowIndex * 7919), 0)
                                .Width(_paper.Stretch())
                                .Height(20f * _fontScale)
                                .Padding(2f * _fontScale)
                                .BackgroundColor(ReferenceEquals(item, node.Tree.SelectedItem) ? PPal.Selected : new PVector.Color(0f, 0f, 0f, 0f))
                                .Text(text, _fallbackFont)
                                .FontSize(BodyFontSize * _fontScale)
                                .TextColor(PPal.Text)
                                .OnClick(_ => node.Tree.Select(item));
                            rowIndex++;
                            if (item.Expanded)
                                foreach (var child in item.Children) EmitRow(child, depth + 1);
                        }
                        foreach (var item in node.Tree.Items) EmitRow(item, 0);
                    }
                    return;
                }
                case UIWidgetKind.Viewport:
                {
                    // Dumb viewport: camera -> texture. The engine supplies the
                    // element id and the background; the host supplies the texture
                    // and resizes its render target from the laid-out rect.
                    long viewId = node.ViewId != 0 ? node.ViewId : node.Id;
                    _activeViewportIds.Add(node.Id);
                    _viewportViewIds[node.Id] = viewId;
                    el = _paper.Box(idStr, pid, 0)
                        .Width(_paper.Stretch())
                        .Height(_paper.Stretch())
                        .BackgroundColor(ParseColor(node.Color, new PVector.Color(0.06f, 0.06f, 0.08f, 1f)))
                        .Clip()
                        .OnPostLayout((_, r) =>
                        {
                            _viewportRects[node.Id] = r;
                            SetViewportRectOverride(node.Id, r);
                        });

                    using (el.Enter())
                    {
                        var texture = GetViewportTexture(viewId);
                        if (texture != null)
                        {
                            _paper.Draw((canvas, rect) =>
                            {
                                canvas.DrawImage(texture,
                                    (float)rect.Min.X, (float)rect.Min.Y,
                                    (float)rect.Size.X, (float)rect.Size.Y);
                            });
                        }

                        if (byParent.TryGetValue(node.Id, out var viewportKids))
                            foreach (var c in viewportKids) BuildNode(c, byParent, depth + 1);
                    }
                    return;
                }
                case UIWidgetKind.Image:
                case UIWidgetKind.Icon:
                {
                    var texture = LoadImageTexture(node.ImageSource, node.Color);
                    float width = node.Width > 0f
                        ? node.Width
                        : texture is PaperCanvasRenderer.PaperTexture sized ? sized.Width : 32f;
                    float height = node.Height > 0f
                        ? node.Height
                        : texture is PaperCanvasRenderer.PaperTexture sized2 ? sized2.Height : 32f;

                    el = _paper.Box(idStr, pid, 0)
                        .Width(width)
                        .Height(height)
                        .Clip()
                        .OnClick(_ => node.OnClick?.Invoke());
                    using (el.Enter())
                    {
                        if (texture != null)
                        {
                            _paper.Draw((canvas, rect) => canvas.DrawImage(
                                texture,
                                (float)rect.Min.X,
                                (float)rect.Min.Y,
                                (float)rect.Size.X,
                                (float)rect.Size.Y));
                        }
                    }
                    return;
                }
                case UIWidgetKind.NodeGraph:
                case UIWidgetKind.Panel:
                default:
                    el=_paper.Box(idStr,pid,0);
                    if(!string.IsNullOrEmpty(node.Text)) el.Text(node.Text, _fallbackFont).FontSize(BodyFontSize * _fontScale);
                    break;
                case UIWidgetKind.FileDialog:
                    BuildFileDialog(node, idStr, pid);
                    return;
                case UIWidgetKind.DockSpace:
                {
                    // The toolkit owns the layout: build/reuse the dock tree, then let it draw.
                    BuildDockSpace(node, byParent);
                    return;
                }
                case UIWidgetKind.DockPanel:
                    // Rendered by the dock panel's own draw pass; never emitted directly.
                    return;
                case UIWidgetKind.PropertyGrid:
                {
                    el = _paper.Box(idStr, pid, 0).LayoutType(global::Prowl.PaperUI.LayoutType.Column)
                        .Width(_paper.Stretch()).Height(_paper.Auto);
                    using (el.Enter())
                    {
                        for (int t = 0; t < node.Targets.Count; t++)
                        {
                            var target = node.Targets[t];
                            if (target == null) continue;
                            if (node.Text == "1")
                            {
                                _paper.Box($"{idStr}_h{t}", pid ^ (t * 7919), 0)
                                    .Width(_paper.Stretch()).Height(22f * _fontScale).Padding(4f * _fontScale, 4f * _fontScale, 0, 0)
                                    .Text(target.GetType().Name, _fallbackFont)
                                    .FontSize(BodyFontSize * _fontScale).TextColor(PPal.Muted);
                            }
                            try
                            {
                                var adapter = new PaperInspectorAdapter(
                                    _paper, $"{idStr}_pg{t}",
                                    changed: () => { try { node.OnDirty?.Invoke(); } catch { } },
                                    font: _fallbackFont);
                                adapter.Render(target);
                            }
                            catch (Exception ex)
                            {
                                V12.Core.GameRoot.Log?.Warning(ex, "[ProwlPaperRenderer] PropertyGrid {Id}", node.Id);
                            }
                        }
                    }
                    return;
                }
                case UIWidgetKind.Tabs:
                {
                    el = _paper.Box(idStr, pid, 0).LayoutType(global::Prowl.PaperUI.LayoutType.Column)
                        .Gap(4f).Width(_paper.Stretch()).Height(_paper.Auto);
                    using (el.Enter())
                    {
                        if (node.Items.Count > 0)
                        {
                            var strip = global::Prowl.OrigamiUI.Origami.Tabs(
                                _paper, $"{idStr}_strip", node.SelectedIndex,
                                i => { try { node.OnSelected?.Invoke(i); } catch { } });
                            if (node.Bool) strip.Pills();
                            if (node.Height > 0) strip.Height(node.Height);
                            foreach (var title in node.Items) strip.Tab(title ?? "");
                            strip.Show();
                        }

                        if (byParent.TryGetValue(node.Id, out var tabKids))
                            foreach (var c in tabKids)
                            {
                                if (c.TabIndex >= 0 && c.TabIndex != node.SelectedIndex) continue;
                                BuildNode(c, byParent, depth + 1);
                            }
                    }
                    return;
                }
                case UIWidgetKind.Table:
                {
                    var table = global::Prowl.OrigamiUI.Origami.Table(
                        _paper, idStr, node.SelectedIndex,
                        i => { try { node.OnSelected?.Invoke(i); } catch { } });
                    foreach (var header in node.Columns) table.Column(header ?? "");
                    table.RowHeight(node.RowHeight > 0 ? node.RowHeight : 26f);
                    table.Bordered(node.Bordered);
                    if (node.Width > 0 && node.Height > 0) table.Scroll(node.Width, node.Height);
                    var ink = global::Prowl.OrigamiUI.Origami.Current.Ink.C500;
                    foreach (var row in node.Rows)
                    {
                        var r = table.Row();
                        foreach (var cell in row) r.Cell(cell ?? "", ink);
                    }
                    table.Show();
                    return;
                }
                case UIWidgetKind.Dropdown:
                {
                    var dd = global::Prowl.OrigamiUI.Origami.Dropdown(
                        _paper, idStr, node.SelectedIndex,
                        i => { try { node.OnSelected?.Invoke(i); } catch { } },
                        node.Items);
                    if (!string.IsNullOrEmpty(node.Placeholder)) dd.Placeholder(node.Placeholder);
                    if (node.Bool) dd.Searchable();
                    if (node.Width > 0) dd.Width(global::Prowl.PaperUI.LayoutEngine.UnitValue.Pixels(node.Width));
                    dd.Show();
                    return;
                }
                case UIWidgetKind.Separator:
                    global::Prowl.OrigamiUI.Origami.Separator(_paper, idStr).Show();
                    return;
                case UIWidgetKind.Spinner:
                {
                    var sp = global::Prowl.OrigamiUI.Origami.Spinner(_paper, idStr);
                    float size = node.Width;
                    if (size > 0 && size <= 16) sp.XS();
                    else if (size > 0 && size <= 24) sp.SM();
                    else if (size > 0 && size <= 40) sp.MD();
                    else sp.LG();
                    sp.Show();
                    return;
                }
            }
            using(el.Enter()){
                if(byParent.TryGetValue(node.Id,out var kids))
                    foreach(var c in kids) BuildNode(c, byParent, depth+1);
            }
        }
        /// <summary>Slim proportional scrollbar on the right edge of a scroll node.</summary>
        private static void DrawScrollBar(global::Prowl.Quill.Canvas canvas, PVector.Rect rect, UINode node)
        {
            int total = node.ScrollItems;
            int visible = node.ScrollVisible;
            if (total <= visible || visible <= 0 || rect.Size.Y <= 8f) return;

            const float barWidth = 3f;
            float trackX = rect.Min.X + rect.Size.X - barWidth - 2f;
            float trackY = rect.Min.Y + 2f;
            float trackH = rect.Size.Y - 4f;

            float thumbH = MathF.Max(18f, trackH * visible / total);
            int max = total - visible;
            float t = max > 0 ? Math.Clamp((float)node.ScrollOffset / max, 0f, 1f) : 0f;
            float thumbY = trackY + (trackH - thumbH) * t;

            canvas.RoundedRectFilled(trackX, thumbY, barWidth, thumbH, barWidth * 0.5f,
                new PVector.Color32(74, 80, 94, 255));
        }

        /// <summary>Top-right tri-colour axis cross for a viewport.</summary>
        private static void DrawAxisGizmo(global::Prowl.Quill.Canvas canvas, PVector.Rect rect, UINode node)
        {
            float radius = node.GizmoRadius > 0f ? node.GizmoRadius : 26f;
            float cx = rect.Min.X + rect.Size.X - radius - 20f;
            float cy = rect.Min.Y + radius + 20f;

            var colors = new[]
            {
                new PVector.Color32(232, 96, 96, 255),
                new PVector.Color32(110, 214, 120, 255),
                new PVector.Color32(108, 156, 246, 255),
            };

            canvas.SetStrokeWidth(2f);
            canvas.SetStrokeCap(global::Prowl.Quill.EndCapStyle.Round);
            for (int i = 0; i < 3 && node.GizmoAxes.Length >= (i + 1) * 2; i++)
            {
                float dx = node.GizmoAxes[i * 2];
                float dy = node.GizmoAxes[i * 2 + 1];
                if (MathF.Abs(dx) < 0.001f && MathF.Abs(dy) < 0.001f)
                    continue;

                canvas.SetStrokeColor(colors[i]);
                canvas.BeginPath();
                canvas.MoveTo(cx, cy);
                canvas.LineTo(cx + dx * radius, cy - dy * radius);
                canvas.Stroke();
            }

            canvas.CircleFilled(cx, cy, 2.5f, new PVector.Color32(210, 210, 214, 255), 16);
        }

        private const float PieDegToRad = 0.0174532924f;

        /// <summary>Paints every sector of a <see cref="UINode"/> pie menu.</summary>
        private static void DrawPieMenu(global::Prowl.Quill.Canvas canvas, PVector.Rect rect, UINode node)
        {
            int count = node.PieColors.Count;
            if (count <= 0 || rect.Size.X <= 1f || rect.Size.Y <= 1f)
                return;

            float size = MathF.Min(rect.Size.X, rect.Size.Y);
            float cx = rect.Min.X + rect.Size.X * 0.5f;
            float cy = rect.Min.Y + rect.Size.Y * 0.5f;
            float outerFrac = Math.Clamp(node.PieOuterRadius <= 0f ? 1f : node.PieOuterRadius, 0.05f, 1f);
            float outer = size * 0.5f * outerFrac;
            float inner = outer * Math.Clamp(node.PieInnerRadius, 0f, 0.95f);
            float span = 360f / count;
            float gap = Math.Clamp(node.PieGapDegrees, 0f, MathF.Max(0f, span - 2f));
            float sweepRad = (span - gap) * PieDegToRad;
            float corner = MathF.Max(0f, node.PieCornerRadius);

            var sliceFallback = ParseColor(node.PieSliceColor, PPal.Raised);
            var selected = string.IsNullOrWhiteSpace(node.PieSelectedColor)
                ? new PVector.Color(0f, 0f, 0f, 0f)
                : ParseColor(node.PieSelectedColor, PPal.Accent);
            var border = ParseColor(node.PieBorderColor, PPal.Border);
            int selectedIndex = node.PieSelectedIndex;

            for (int i = 0; i < count; i++)
            {
                float centerDeg = node.PieStartAngleDegrees + i * span;
                float a0 = (centerDeg - (span - gap) * 0.5f) * PieDegToRad;
                float a1 = (centerDeg + (span - gap) * 0.5f) * PieDegToRad;

                string hex = i < node.PieColors.Count ? node.PieColors[i] : "";
                var fill = i == selectedIndex && selected.A > 0.004f
                    ? selected
                    : ParseColor(hex, sliceFallback);

                DrawPieSector(canvas, cx, cy, inner, outer, a0, a1, sweepRad, corner,
                    fill, border, node.BorderWidth);
            }

            // The selection outline goes last so it sits above every slice edge,
            // including the AA fringe of the neighbour that follows it.
            var selection = string.IsNullOrWhiteSpace(node.PieSelectedBorderColor)
                ? new PVector.Color(0f, 0f, 0f, 0f)
                : ParseColor(node.PieSelectedBorderColor, PPal.Accent);

            if (node.PieSelectedBorderWidth > 0.01f && selection.A > 0.004f &&
                selectedIndex >= 0 && selectedIndex < count)
            {
                float centerDeg = node.PieStartAngleDegrees + selectedIndex * span;
                float a0 = (centerDeg - (span - gap) * 0.5f) * PieDegToRad;
                float a1 = (centerDeg + (span - gap) * 0.5f) * PieDegToRad;

                canvas.BeginPath();
                AddPieSectorPath(canvas, cx, cy, inner, outer, a0, a1, sweepRad, corner);
                canvas.SetStrokeColor(selection);
                canvas.SetStrokeWidth(node.PieSelectedBorderWidth);
                canvas.SetStrokeJoint(global::Prowl.Quill.JointStyle.Round);
                canvas.Stroke();
            }
        }

        /// <summary>One filled annular sector with optional rounded corners.</summary>
        private static void DrawPieSector(
            global::Prowl.Quill.Canvas canvas,
            float cx, float cy,
            float inner, float outer,
            float a0, float a1, float sweepRad, float corner,
            PVector.Color fill, PVector.Color border, float borderWidth)
        {
            canvas.SetFillColor(fill);
            canvas.BeginPath();
            AddPieSectorPath(canvas, cx, cy, inner, outer, a0, a1, sweepRad, corner);
            canvas.FillComplexAA();

            if (borderWidth > 0.01f && border.A > 0.004f)
            {
                canvas.SetStrokeColor(border);
                canvas.SetStrokeWidth(borderWidth);
                canvas.SetStrokeJoint(global::Prowl.Quill.JointStyle.Round);
                canvas.Stroke();
            }
        }

        /// <summary>Builds the sector outline: inner arc, radial edge, outer arc.</summary>
        private static void AddPieSectorPath(
            global::Prowl.Quill.Canvas canvas,
            float cx, float cy,
            float inner, float outer,
            float a0, float a1, float sweepRad, float corner)
        {
            static float Px(float r, float a, float cx, float cy, out float y)
            {
                y = cy + MathF.Sin(a) * r;
                return cx + MathF.Cos(a) * r;
            }

            if (inner <= 0.5f || corner < 0.25f)
            {
                // Full pie or sharp sector: centre, outer arc, back to centre.
                canvas.MoveTo(cx, cy);
                canvas.LineTo(Px(outer, a0, cx, cy, out float sy0), sy0);
                canvas.Arc(cx, cy, outer, a0, a1);
                canvas.ClosePath();
                return;
            }

            float thickness = outer - inner;
            float trim = MathF.Min(corner, MathF.Min(thickness * 0.5f, inner * sweepRad * 0.45f));
            float dOuter = trim / MathF.Max(1f, outer);
            float dInner = trim / MathF.Max(1f, inner);

            float startInner = Px(inner, a0 + dInner, cx, cy, out float siy);
            float endInner = Px(inner, a1 - dInner, cx, cy, out float eiy);
            float startOuter = Px(outer, a0 + dOuter, cx, cy, out float soy);

            float ci0x = Px(inner, a0, cx, cy, out float ci0y);
            float co0x = Px(outer, a0, cx, cy, out float co0y);
            float co1x = Px(outer, a1, cx, cy, out float co1y);
            float ci1x = Px(inner, a1, cx, cy, out float ci1y);

            canvas.MoveTo(startInner, siy);
            // inner-start corner
            canvas.QuadraticCurveTo(ci0x, ci0y, Px(inner + trim, a0, cx, cy, out float ir0y), ir0y);
            // radial edge outward
            canvas.LineTo(Px(outer - trim, a0, cx, cy, out float or0y), or0y);
            // outer-start corner
            canvas.QuadraticCurveTo(co0x, co0y, startOuter, soy);
            // outer arc
            canvas.Arc(cx, cy, outer, a0 + dOuter, a1 - dOuter);
            // outer-end corner
            canvas.QuadraticCurveTo(co1x, co1y, Px(outer - trim, a1, cx, cy, out float or1y), or1y);
            // radial edge inward
            canvas.LineTo(Px(inner + trim, a1, cx, cy, out float ir1y), ir1y);
            // inner-end corner
            canvas.QuadraticCurveTo(ci1x, ci1y, endInner, eiy);
            // inner arc back to the start
            canvas.Arc(cx, cy, inner, a1 - dInner, a0 + dInner, true);
            canvas.ClosePath();
        }

        /// <summary>Maps a normalized pointer position to a sector index, or -1.</summary>
        private static int HitTestPie(UINode node, float nx, float ny)
        {
            int count = node.PieColors.Count;
            if (count <= 0)
                return -1;

            float w = node.Width > 0f ? node.Width : 1f;
            float h = node.Height > 0f ? node.Height : 1f;
            float min = MathF.Max(1f, MathF.Min(w, h));
            float outer = Math.Clamp(node.PieOuterRadius <= 0f ? 1f : node.PieOuterRadius, 0.05f, 1f);
            float inner = outer * Math.Clamp(node.PieInnerRadius, 0f, 0.95f);

            float dx = (nx - 0.5f) * (w / min) * 2f;
            float dy = (ny - 0.5f) * (h / min) * 2f;
            float radius = MathF.Sqrt(dx * dx + dy * dy);
            if (radius > outer || radius < inner)
                return -1;

            float deg = MathF.Atan2(dy, dx) / PieDegToRad;
            float fromStart = (deg - node.PieStartAngleDegrees) % 360f;
            if (fromStart < 0f) fromStart += 360f;
            return Math.Clamp((int)(fromStart / (360f / count)), 0, count - 1);
        }

        /// <summary>Value when a slider drag started, keyed by UI node id.</summary>
        private static readonly ConcurrentDictionary<long, float> SliderDragStart = new();

        /// <summary>Buttons currently held down, keyed by UI node id. Drives the
        /// extruded-button press sink (face translates down into its wall).</summary>
        private static readonly ConcurrentDictionary<long, bool> PressedButtons = new();

        private static readonly ConcurrentDictionary<string, PVector.Color> ParsedColors =
            new(StringComparer.OrdinalIgnoreCase);

        private static PVector.Color ParseColor(string hex, PVector.Color fallback){
            if(string.IsNullOrWhiteSpace(hex)) return fallback;

            string key = hex.Trim().TrimStart('#');
            if (ParsedColors.TryGetValue(key, out var cached)) return cached;

            PVector.Color parsed = fallback;
            try{
                if(key.Length==6) parsed = new PVector.Color(Convert.ToByte(key.Substring(0,2),16)/255f, Convert.ToByte(key.Substring(2,2),16)/255f, Convert.ToByte(key.Substring(4,2),16)/255f, 1f);
                else if(key.Length==8) parsed = new PVector.Color(Convert.ToByte(key.Substring(0,2),16)/255f, Convert.ToByte(key.Substring(2,2),16)/255f, Convert.ToByte(key.Substring(4,2),16)/255f, Convert.ToByte(key.Substring(6,2),16)/255f);
            }catch{}
            ParsedColors[key] = parsed;
            return parsed;
        }

        // World-space canvases: each root canvas with ScreenSpace == false gets its
        // own Paper surface here; the host bakes it to a texture and draws the quad.
        private Func<long, int, int, PaperCanvasRenderer>? _worldCanvasRendererFactory;
        private PaperWorldCanvasSystem? _worldCanvases;

        /// <summary>Host hook that creates the canvas backend for a world surface
        /// (MonoGame render-target renderer, Raylib texture renderer...). Setting it
        /// enables <see cref="WorldCanvases"/>; null disables world-space UI.</summary>
        public Func<long, int, int, PaperCanvasRenderer>? WorldCanvasRendererFactory
        {
            get => _worldCanvasRendererFactory;
            set
            {
                if (ReferenceEquals(_worldCanvasRendererFactory, value)) return;
                _worldCanvasRendererFactory = value;
                _worldCanvases?.Dispose();
                _worldCanvases = value != null ? new PaperWorldCanvasSystem(value) : null;
            }
        }

        public PaperWorldCanvasSystem? WorldCanvases => _worldCanvases;

        /// <summary>
        /// True when world-space canvases are laid out and drawn by another owner
        /// (NovaV2 hands them to <c>PaperUiSource</c>). The screen overlay then
        /// skips them instead of drawing a second, screen-space copy.
        /// </summary>
        public bool WorldCanvasesExternal { get; set; }
    }
}













