using System;
using System.Collections.Generic;
using System.Linq;
using POrigami = global::Prowl.OrigamiUI;

namespace V12.Core.UI.Paper
{
    /// <summary>
    /// Bridges a <see cref="V12.Core.Rendering.UINode"/> subtree onto Origami's real
    /// <c>DockSpace</c> / <c>DockNode</c> / <c>DockPanel</c> tree.
    ///
    /// Engine elements own the dock structure (a <c>DockSpaceComponent</c> with
    /// <c>DockPanelComponent</c> children), and this host builds the Origami tree once per
    /// structural change, then lets Origami draw and manage it: drag splitters, reorder and
    /// tear out tabs, floating windows, tab close buttons.
    ///
    /// Each <see cref="OrigamiDockPanel"/> renders the owning element's children into its body
    /// through the renderer's normal node→Paper mapping, so panel content is ordinary V12 UI
    /// (labels, buttons, code editors, viewports...).
    /// </summary>
    internal sealed class OrigamiDockHost
    {
        private readonly ProwlPaperRenderer _renderer;
        private readonly long _elementId;
        private string _signature = "";
        private string _activeTab = "";

        private POrigami.DockSpace? _space;
        private readonly Dictionary<long, OrigamiDockPanel> _panels = new();

        public OrigamiDockHost(ProwlPaperRenderer renderer, long elementId)
        {
            _renderer = renderer;
            _elementId = elementId;
        }

        /// <summary>True when the panel set changed and the Origami tree was rebuilt.</summary>
        public bool Sync(IReadOnlyList<V12.Core.Rendering.UINode> panels, string activeTab = "")
        {
            // Only the panel set rebuilds the tree. A tab request is applied to
            // the live tree, and a title change (e.g. the scene tab's file name
            // or dirty star) is pushed into the existing adapter, so neither
            // resets splitter positions the user dragged.
            var sig = string.Join("|", panels.Select(p =>
                $"{p.Id}:{p.DockSplit}:{p.SplitRatio:F3}:{(p.Floating ? 1 : 0)}"));

            bool rebuilt = false;
            if (sig != _signature || _space == null)
            {
                // Keep whatever tab each leaf had open, so a structural rebuild
                // (a panel added, a renamed document, a scale change) does not
                // jump the user to the last tab.
                var previousActive = ActivePanelIds(_space);

                _signature = sig;
                rebuilt = true;
                _activeTab = "";

                // Reuse per-panel adapters so Origami keeps tab/dock identity across rebuilds.
                var adapters = new List<OrigamiDockPanel>(panels.Count);
                foreach (var p in panels)
                {
                    if (!_panels.TryGetValue(p.Id, out var adapter))
                    {
                        adapter = new OrigamiDockPanel(_renderer, p.Id);
                        _panels[p.Id] = adapter;
                    }
                    adapter.Configure(p.Text, p.Closable);
                    // Panels are permanent editor surfaces; a close request must
                    // not keep one hidden across a later layout rebuild.
                    adapter.IsOpen = true;
                    adapters.Add(adapter);
                }

                // Build the tree: tab joins accumulate into the current leaf; split joins nest.
                POrigami.DockNode? root = null;
                POrigami.DockNode? currentLeaf = null;
                var leaves = new List<POrigami.DockNode>();

                for (int i = 0; i < panels.Count; i++)
                {
                    var panel = panels[i];
                    var adapter = adapters[i];

                    if (panel.Floating)
                    {
                        adapter.IsOpen = true;
                        _pendingFloating.Add((adapter, panel));
                        continue;
                    }

                    if (root == null)
                    {
                        currentLeaf = POrigami.DockNode.Leaf(adapter);
                        leaves.Add(currentLeaf);
                        root = currentLeaf;
                        continue;
                    }

                    switch (panel.DockSplit)
                    {
                        case 1: // horizontal
                        {
                            var leaf = POrigami.DockNode.Leaf(adapter);
                            leaves.Add(leaf);
                            root = POrigami.DockNode.Split(
                                POrigami.SplitDirection.Horizontal,
                                Math.Clamp(panel.SplitRatio, 0.05f, 0.95f), root, leaf);
                            currentLeaf = leaf;
                            break;
                        }
                        case 2: // vertical
                        {
                            var leaf = POrigami.DockNode.Leaf(adapter);
                            leaves.Add(leaf);
                            root = POrigami.DockNode.Split(
                                POrigami.SplitDirection.Vertical,
                                Math.Clamp(panel.SplitRatio, 0.05f, 0.95f), root, leaf);
                            currentLeaf = leaf;
                            break;
                        }
                        default: // tab
                        {
                            currentLeaf ??= POrigami.DockNode.Leaf();
                            currentLeaf.Tabs ??= new List<POrigami.DockPanel>();
                            currentLeaf.Tabs.Add(adapter);
                            currentLeaf.ActiveTabIndex = currentLeaf.Tabs.Count - 1;
                            if (root == null) root = currentLeaf;
                            break;
                        }
                    }
                }

                _space = new POrigami.DockSpace(root ?? POrigami.DockNode.Leaf());

                if (previousActive.Count > 0)
                {
                    foreach (var leaf in leaves)
                    {
                        if (leaf.Tabs == null) continue;
                        for (int i = 0; i < leaf.Tabs.Count; i++)
                        {
                            if (leaf.Tabs[i] is not OrigamiDockPanel panel) continue;
                            if (!previousActive.Contains(panel.ElementId)) continue;
                            leaf.ActiveTabIndex = i;
                            break;
                        }
                    }
                }

                foreach (var (adapter, panel) in _pendingFloating)
                {
                    _space.FloatingWindows.Add(new POrigami.FloatingWindow(
                        POrigami.DockNode.Leaf(adapter),
                        new Prowl.Vector.Float2(panel.FloatingX, panel.FloatingY),
                        new Prowl.Vector.Float2(panel.FloatingWidth, panel.FloatingHeight)));
                }
                _pendingFloating.Clear();
            }
            else
            {
                // Same panel set: keep the tree (and every split ratio), but
                // refresh captions/closability in place so retitling a tab
                // shows immediately without a rebuild.
                foreach (var p in panels)
                {
                    if (!_panels.TryGetValue(p.Id, out var adapter)) continue;
                    adapter.Configure(p.Text, p.Closable);
                    adapter.IsOpen = true;
                }
            }

            if (!string.IsNullOrEmpty(activeTab) &&
                (rebuilt || !string.Equals(activeTab, _activeTab, StringComparison.Ordinal)))
            {
                if (ActivateIn(_space!.Root, activeTab))
                    _activeTab = activeTab;
            }
            else if (string.IsNullOrEmpty(activeTab))
            {
                _activeTab = "";
            }

            return rebuilt;
        }

        private static bool ActivateIn(POrigami.DockNode node, string title)
        {
            if (node.Tabs != null)
            {
                for (int i = 0; i < node.Tabs.Count; i++)
                {
                    if (!string.Equals(node.Tabs[i].Title, title, StringComparison.Ordinal)) continue;
                    node.ActiveTabIndex = i;
                    return true;
                }
                return false;
            }

            return (node.ChildA != null && ActivateIn(node.ChildA, title))
                || (node.ChildB != null && ActivateIn(node.ChildB, title));
        }

        private static HashSet<long> ActivePanelIds(POrigami.DockSpace? space)
        {
            var ids = new HashSet<long>();
            if (space?.Root != null)
                CollectActiveIds(space.Root, ids);
            return ids;
        }

        private static void CollectActiveIds(POrigami.DockNode node, HashSet<long> ids)
        {
            if (node.Tabs != null)
            {
                if (node.Tabs.Count == 0) return;
                int index = Math.Clamp(node.ActiveTabIndex, 0, node.Tabs.Count - 1);
                if (node.Tabs[index] is OrigamiDockPanel panel)
                    ids.Add(panel.ElementId);
                return;
            }

            if (node.ChildA != null) CollectActiveIds(node.ChildA, ids);
            if (node.ChildB != null) CollectActiveIds(node.ChildB, ids);
        }

        private readonly List<(OrigamiDockPanel Panel, V12.Core.Rendering.UINode Node)> _pendingFloating = new();

        public void Draw(Prowl.PaperUI.Paper paper, float x, float y, float w, float h)
            => _space?.Draw(paper, x, y, w, h);

        public void Forget(long panelId)
        {
            _panels.Remove(panelId);
            // Editor panels are permanent. If a close slips through anyway, a
            // rebuild puts the panel back rather than losing it for the session.
            _signature = "";
        }
    }

    /// <summary>
    /// Origami <see cref="POrigami.DockPanel"/> backed by a V12 element: the panel body is
    /// rendered by the host renderer emitting that element's children.
    /// </summary>
    internal sealed class OrigamiDockPanel : POrigami.DockPanel
    {
        private readonly ProwlPaperRenderer _renderer;
        private readonly long _elementId;
        private string _title = "Panel";
        private bool _closable = true;

        public OrigamiDockPanel(ProwlPaperRenderer renderer, long elementId)
        {
            _renderer = renderer;
            _elementId = elementId;
        }

        public long ElementId => _elementId;

        public void Configure(string? title, bool closable)
        {
            _title = string.IsNullOrEmpty(title) ? "Panel" : title!;
            _closable = closable;
        }

        public override string Title => _title;

        /// <summary>Origami reserves a right-hand header strip for custom controls
        /// and draws the tab close glyph in it. The editor's panels are permanent,
        /// so the strip is removed instead of offering a close that cannot be undone.</summary>
        public override float HeaderWidth => 0f;

        public override void OnGUI(Prowl.PaperUI.Paper paper, float width, float height)
        {
            _renderer.EmitDockPanelBody(this, _elementId, width, height);
        }

        public override void OnClosed()
        {
            IsOpen = false;
            try { _renderer.NotifyDockPanelClosed(_elementId); } catch { }
        }
    }
}
