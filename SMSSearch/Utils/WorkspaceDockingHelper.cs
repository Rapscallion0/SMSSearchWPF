#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;

namespace SMS_Search.Utils
{
    /// <summary>
    /// Helpers for intuitive AvalonDock panel management: smart auto-hide edge selection,
    /// pinning to any window edge, 1-click bottom-tab grouping, and docking to outer edges.
    /// </summary>
    public static class WorkspaceDockingHelper
    {
        public static readonly DependencyProperty EnableSmartAutoHideProperty =
            DependencyProperty.RegisterAttached(
                "EnableSmartAutoHide",
                typeof(bool),
                typeof(WorkspaceDockingHelper),
                new PropertyMetadata(false, OnEnableSmartAutoHideChanged));

        public static bool GetEnableSmartAutoHide(DependencyObject obj) =>
            (bool)obj.GetValue(EnableSmartAutoHideProperty);

        public static void SetEnableSmartAutoHide(DependencyObject obj, bool value) =>
            obj.SetValue(EnableSmartAutoHideProperty, value);

        public static Func<string?, (double MinWidth, double MinHeight)?>? MinSizeProvider { get; set; }

        public static event EventHandler? WorkspaceLayoutModified;

        private sealed class SmartAutoHideCommand : ICommand
        {
            private readonly WeakReference<LayoutAnchorableItem> _itemRef;

            public SmartAutoHideCommand(LayoutAnchorableItem item)
            {
                _itemRef = new WeakReference<LayoutAnchorableItem>(item);
            }

            public event EventHandler? CanExecuteChanged
            {
                add => CommandManager.RequerySuggested += value;
                remove => CommandManager.RequerySuggested -= value;
            }

            public bool CanExecute(object? parameter)
            {
                if (!_itemRef.TryGetTarget(out var item)) return false;
                return item.LayoutElement is LayoutAnchorable anchorable && anchorable.CanAutoHide;
            }

            public void Execute(object? parameter)
            {
                if (!_itemRef.TryGetTarget(out var item)) return;
                if (item.LayoutElement is not LayoutAnchorable anchorable) return;

                var manager = anchorable.Root?.Manager as DockingManager;
                var minSize = MinSizeProvider?.Invoke(anchorable.ContentId);
                SmartToggleAutoHide(manager, anchorable, minSize?.MinWidth, minSize?.MinHeight);
                WorkspaceLayoutModified?.Invoke(anchorable, EventArgs.Empty);
            }
        }

        private static void OnEnableSmartAutoHideChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not LayoutAnchorableItem item) return;

            var descriptor = DependencyPropertyDescriptor.FromProperty(
                LayoutAnchorableItem.AutoHideCommandProperty,
                typeof(LayoutAnchorableItem));

            if ((bool)e.NewValue)
            {
                EnsureSmartAutoHideCommand(item);
                descriptor?.AddValueChanged(item, OnAutoHideCommandReassigned);
            }
            else
            {
                descriptor?.RemoveValueChanged(item, OnAutoHideCommandReassigned);
            }
        }

        private static void OnAutoHideCommandReassigned(object? sender, EventArgs e)
        {
            if (sender is LayoutAnchorableItem item && GetEnableSmartAutoHide(item))
            {
                EnsureSmartAutoHideCommand(item);
            }
        }

        private static void EnsureSmartAutoHideCommand(LayoutAnchorableItem item)
        {
            if (item.AutoHideCommand is not SmartAutoHideCommand)
            {
                item.SetCurrentValue(LayoutAnchorableItem.AutoHideCommandProperty, new SmartAutoHideCommand(item));
            }
        }

        public static void RaiseWorkspaceLayoutModified(object? sender = null) =>
            WorkspaceLayoutModified?.Invoke(sender, EventArgs.Empty);

        public static AnchorSide DetermineSmartAutoHideSide(LayoutAnchorable anchorable, DockingManager? manager = null)
        {
            if (anchorable == null) throw new ArgumentNullException(nameof(anchorable));

            // 1. Visual edge-proximity detection when rendered inside DockingManager
            if (manager != null &&
                manager.ActualWidth > 0 &&
                manager.ActualHeight > 0 &&
                TryGetPaneBoundsInManager(anchorable, manager, out Rect bounds))
            {
                bool spansUpperBand = bounds.Top <= 20 && bounds.Bottom < manager.ActualHeight - 40;
                bool spansLowerBand = bounds.Bottom >= manager.ActualHeight - 20 && bounds.Top > 40;
                bool touchesRightEdge = bounds.Right >= manager.ActualWidth - 20 && bounds.Left >= manager.ActualWidth * 0.40;
                bool touchesLeftEdge = bounds.Left <= 20 && bounds.Right <= manager.ActualWidth * 0.60;

                if (spansUpperBand && bounds.Width >= manager.ActualWidth * 0.45)
                {
                    return AnchorSide.Top;
                }

                if (spansLowerBand && bounds.Width >= manager.ActualWidth * 0.45)
                {
                    return AnchorSide.Bottom;
                }

                if (touchesRightEdge && bounds.Width < manager.ActualWidth * 0.60)
                {
                    return AnchorSide.Right;
                }

                if (touchesLeftEdge && bounds.Width < manager.ActualWidth * 0.60 && !spansUpperBand && !spansLowerBand)
                {
                    return AnchorSide.Left;
                }
            }

            // 2. Structural tree detection from LayoutRoot.RootPanel
            if (anchorable.Root is LayoutRoot root && root.RootPanel != null)
            {
                var side = DetermineSideFromLayoutTree(root.RootPanel, anchorable);
                if (side.HasValue)
                {
                    return side.Value;
                }
            }

            // 3. Sensible default fallback based on panel role
            return anchorable.ContentId?.ToUpperInvariant() switch
            {
                "SEARCHCRITERIA" or "SQLEDITOR" => AnchorSide.Top,
                "RESULTS" => AnchorSide.Bottom,
                _ => AnchorSide.Right
            };
        }

        private static AnchorSide? DetermineSideFromLayoutTree(LayoutPanel rootPanel, LayoutAnchorable anchorable)
        {
            var chain = new List<ILayoutElement>();
            ILayoutElement? current = anchorable;
            while (current != null)
            {
                chain.Add(current);
                if (ReferenceEquals(current, rootPanel)) break;
                current = current.Parent as ILayoutElement;
            }

            if (chain.Count < 2 || !ReferenceEquals(chain[^1], rootPanel))
            {
                return null;
            }

            // Examine outer-to-inner orientable groups
            if (rootPanel.Orientation == Orientation.Horizontal)
            {
                var visibleRootChildren = rootPanel.Children.Where(IsLayoutElementVisible).ToList();
                int branchIdx = chain[^2] is ILayoutPanelElement topBranch
                    ? visibleRootChildren.IndexOf(topBranch)
                    : -1;

                if (visibleRootChildren.Count > 1 && branchIdx == visibleRootChildren.Count - 1)
                {
                    return AnchorSide.Right;
                }

                // Inside the left/main column, look for a nested Vertical group containing this panel
                for (int i = chain.Count - 2; i >= 1; i--)
                {
                    if (chain[i] is ILayoutOrientableGroup vertGroup &&
                        vertGroup.Orientation == Orientation.Vertical &&
                        vertGroup is ILayoutContainer container)
                    {
                        var visibleChildren = container.Children.OfType<ILayoutElement>().Where(IsLayoutElementVisible).ToList();
                        if (visibleChildren.Count > 1)
                        {
                            int idx = visibleChildren.IndexOf(chain[i - 1]);
                            if (idx >= 0)
                            {
                                // Top/upper children (e.g. Search Criteria & SQL Editor above Results) -> Top; bottom child -> Bottom
                                bool hasResultsBelow = visibleChildren
                                    .Skip(idx + 1)
                                    .Any(c => ContainsContentId(c, "Results"));
                                if (idx == 0 || hasResultsBelow)
                                {
                                    return AnchorSide.Top;
                                }
                                if (idx == visibleChildren.Count - 1)
                                {
                                    return AnchorSide.Bottom;
                                }
                            }
                        }
                    }
                }

                if (visibleRootChildren.Count > 1 && branchIdx == 0)
                {
                    return AnchorSide.Left;
                }
            }
            else
            {
                var visibleRootChildren = rootPanel.Children.Where(IsLayoutElementVisible).ToList();
                int branchIdx = chain[^2] is ILayoutPanelElement topBranch
                    ? visibleRootChildren.IndexOf(topBranch)
                    : -1;
                if (visibleRootChildren.Count > 1)
                {
                    if (branchIdx == 0) return AnchorSide.Top;
                    if (branchIdx == visibleRootChildren.Count - 1) return AnchorSide.Bottom;
                }
            }

            return null;
        }

        private static bool ContainsContentId(ILayoutElement element, string contentId)
        {
            if (element is LayoutAnchorable la)
            {
                return string.Equals(la.ContentId, contentId, StringComparison.OrdinalIgnoreCase);
            }

            if (element is ILayoutContainer container)
            {
                return container.Children.OfType<ILayoutElement>().Any(c => ContainsContentId(c, contentId));
            }

            return false;
        }

        private static bool IsLayoutElementVisible(ILayoutElement element) => element switch
        {
            LayoutAnchorable a => a.IsVisible && !a.IsHidden,
            LayoutAnchorablePane p => p.IsVisible,
            LayoutAnchorablePaneGroup pg => pg.IsVisible,
            LayoutPanel lp => lp.IsVisible,
            LayoutDocumentPane dp => dp.IsVisible,
            LayoutDocumentPaneGroup dpg => dpg.IsVisible,
            _ => true
        };

        private static bool TryGetPaneBoundsInManager(LayoutAnchorable anchorable, DockingManager manager, out Rect bounds)
        {
            bounds = Rect.Empty;
            if (anchorable.Parent is not LayoutAnchorablePane pane)
            {
                return false;
            }

            var paneControl = FindVisualChildren<LayoutAnchorablePaneControl>(manager)
                .FirstOrDefault(p => ReferenceEquals(p.Model, pane));

            if (paneControl == null || paneControl.ActualWidth <= 0 || paneControl.ActualHeight <= 0)
            {
                return false;
            }

            try
            {
                var transform = paneControl.TransformToAncestor(manager);
                Point topLeft = transform.Transform(new Point(0, 0));
                bounds = new Rect(topLeft.X, topLeft.Y, paneControl.ActualWidth, paneControl.ActualHeight);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static AnchorSide? GetCurrentAutoHideSide(LayoutRoot root, LayoutAnchorable anchorable)
        {
            if (root == null || anchorable == null || !anchorable.IsAutoHidden)
            {
                return null;
            }

            if (anchorable.Parent is not LayoutAnchorGroup group)
            {
                return null;
            }

            if (ReferenceEquals(group.Parent, root.TopSide)) return AnchorSide.Top;
            if (ReferenceEquals(group.Parent, root.BottomSide)) return AnchorSide.Bottom;
            if (ReferenceEquals(group.Parent, root.LeftSide)) return AnchorSide.Left;
            if (ReferenceEquals(group.Parent, root.RightSide)) return AnchorSide.Right;
            return null;
        }

        public static LayoutAnchorSide GetSideContainer(LayoutRoot root, AnchorSide side) => side switch
        {
            AnchorSide.Top => root.TopSide,
            AnchorSide.Bottom => root.BottomSide,
            AnchorSide.Right => root.RightSide,
            _ => root.LeftSide
        };

        public static void SmartToggleAutoHide(
            DockingManager? manager,
            LayoutAnchorable anchorable,
            double? minWidth = null,
            double? minHeight = null)
        {
            if (anchorable?.Root is not LayoutRoot root) return;

            if (anchorable.IsAutoHidden)
            {
                anchorable.ToggleAutoHide();
                root.CollectGarbage();
                return;
            }

            AnchorSide side = DetermineSmartAutoHideSide(anchorable, manager);
            PinAnchorableToSide(root, anchorable, side, minWidth, minHeight);
        }

        public static void PinAnchorableToSide(
            LayoutRoot root,
            LayoutAnchorable anchorable,
            AnchorSide targetSide,
            double? minWidth = null,
            double? minHeight = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (anchorable == null) throw new ArgumentNullException(nameof(anchorable));

            if (anchorable.IsHidden)
            {
                anchorable.Show();
            }

            if (targetSide == AnchorSide.Top || targetSide == AnchorSide.Bottom)
            {
                double preferredHeight = Math.Max(minHeight ?? 200, 220);
                if (double.IsNaN(anchorable.AutoHideHeight) || anchorable.AutoHideHeight < preferredHeight)
                {
                    anchorable.AutoHideHeight = preferredHeight;
                }
            }
            else
            {
                double preferredWidth = Math.Max(minWidth ?? 280, 300);
                if (double.IsNaN(anchorable.AutoHideWidth) || anchorable.AutoHideWidth < preferredWidth)
                {
                    anchorable.AutoHideWidth = preferredWidth;
                }
            }

            LayoutAnchorSide desiredSide = GetSideContainer(root, targetSide);

            if (anchorable.IsAutoHidden)
            {
                if (GetCurrentAutoHideSide(root, anchorable) == targetSide)
                {
                    return;
                }

                if (anchorable.Parent is LayoutAnchorGroup currentGroup &&
                    currentGroup.Parent is LayoutAnchorSide currentSide)
                {
                    if (currentGroup.Children.Count <= 1)
                    {
                        currentSide.Children.Remove(currentGroup);
                        desiredSide.Children.Add(currentGroup);
                    }
                    else
                    {
                        currentGroup.Children.Remove(anchorable);
                        var newGroup = new LayoutAnchorGroup();
                        ((ILayoutPreviousContainer)newGroup).PreviousContainer =
                            ((ILayoutPreviousContainer)currentGroup).PreviousContainer;
                        ((ILayoutPreviousContainer)newGroup).PreviousContainerId =
                            ((ILayoutPreviousContainer)currentGroup).PreviousContainerId;
                        newGroup.Children.Add(anchorable);
                        desiredSide.Children.Add(newGroup);
                    }
                }

                root.CollectGarbage();
                return;
            }

            if (anchorable.IsFloating)
            {
                anchorable.Dock();
            }

            // Use AvalonDock's native ToggleAutoHide() so PreviousContainer and PreviousContainerIndex are preserved
            anchorable.ToggleAutoHide();

            if (anchorable.Parent is LayoutAnchorGroup pinnedGroup &&
                pinnedGroup.Parent is LayoutAnchorSide actualSide &&
                !ReferenceEquals(actualSide, desiredSide))
            {
                actualSide.Children.Remove(pinnedGroup);
                desiredSide.Children.Add(pinnedGroup);
            }

            root.CollectGarbage();
        }

        public static void GroupAnchorableWithTarget(LayoutAnchorable source, LayoutAnchorable target)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (ReferenceEquals(source, target)) return;

            if (source.IsHidden)
            {
                source.Show();
            }
            if (source.IsAutoHidden)
            {
                source.ToggleAutoHide();
            }

            if (target.IsHidden)
            {
                target.Show();
            }
            if (target.IsAutoHidden)
            {
                target.ToggleAutoHide();
            }

            if (target.Parent is not LayoutAnchorablePane targetPane)
            {
                return;
            }

            if (!ReferenceEquals(source.Parent, targetPane))
            {
                source.Parent?.RemoveChild(source);
                targetPane.Children.Add(source);
            }

            source.IsSelected = true;
            source.IsActive = true;
            (target.Root as LayoutRoot)?.CollectGarbage();
        }

        public static void DockAnchorableToEdge(
            LayoutRoot root,
            LayoutAnchorable anchorable,
            AnchorSide targetSide,
            double? dockSize = null)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (anchorable == null) throw new ArgumentNullException(nameof(anchorable));

            if (anchorable.IsHidden)
            {
                anchorable.Show();
            }
            if (anchorable.IsAutoHidden)
            {
                anchorable.ToggleAutoHide();
            }

            anchorable.Parent?.RemoveChild(anchorable);

            var newPane = new LayoutAnchorablePane(anchorable);
            if (targetSide == AnchorSide.Top || targetSide == AnchorSide.Bottom)
            {
                newPane.DockHeight = new GridLength(dockSize ?? 220, GridUnitType.Pixel);
            }
            else
            {
                newPane.DockWidth = new GridLength(dockSize ?? 280, GridUnitType.Pixel);
            }

            Orientation desiredOrientation = (targetSide == AnchorSide.Top || targetSide == AnchorSide.Bottom)
                ? Orientation.Vertical
                : Orientation.Horizontal;

            if (root.RootPanel == null)
            {
                root.RootPanel = new LayoutPanel(newPane) { Orientation = desiredOrientation };
            }
            else
            {
                if (root.RootPanel.Orientation != desiredOrientation)
                {
                    var oldRoot = root.RootPanel;
                    root.RootPanel = new LayoutPanel(oldRoot) { Orientation = desiredOrientation };
                }

                if (targetSide == AnchorSide.Top || targetSide == AnchorSide.Left)
                {
                    root.RootPanel.Children.Insert(0, newPane);
                }
                else
                {
                    root.RootPanel.Children.Add(newPane);
                }
            }

            anchorable.IsSelected = true;
            anchorable.IsActive = true;
            root.CollectGarbage();
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) yield break;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match)
                {
                    yield return match;
                }

                foreach (var nested in FindVisualChildren<T>(child))
                {
                    yield return nested;
                }
            }
        }
    }
}

