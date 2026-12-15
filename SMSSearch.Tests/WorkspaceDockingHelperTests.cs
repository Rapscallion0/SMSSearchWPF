using System.Linq;
using AvalonDock.Layout;
using SMS_Search.Utils;
using Xunit;
using Orientation = System.Windows.Controls.Orientation;

namespace SMSSearch.Tests
{
    public class WorkspaceDockingHelperTests
    {
        private static (
            LayoutRoot Root,
            LayoutAnchorable SearchCriteria,
            LayoutAnchorable SqlEditor,
            LayoutAnchorable Results,
            LayoutAnchorable RowInspector,
            LayoutAnchorable SavedQueries,
            LayoutAnchorable SelectionStats,
            LayoutAnchorable DateConverter) BuildDefaultLayout()
        {
            var search = new LayoutAnchorable { ContentId = "SearchCriteria", Title = "Search Criteria" };
            var sql = new LayoutAnchorable { ContentId = "SqlEditor", Title = "SQL Editor" };
            var results = new LayoutAnchorable { ContentId = "Results", Title = "Results", CanClose = false };

            var inspector = new LayoutAnchorable { ContentId = "RowInspector", Title = "Row Inspector" };
            var saved = new LayoutAnchorable { ContentId = "SavedQueries", Title = "Saved Queries" };
            var stats = new LayoutAnchorable { ContentId = "SelectionStats", Title = "Selection Statistics" };
            var dateConv = new LayoutAnchorable { ContentId = "DateConverter", Title = "Date Converter" };

            var queryGroup = new LayoutAnchorablePaneGroup
            {
                Orientation = Orientation.Vertical,
                Children =
                {
                    new LayoutAnchorablePane(search),
                    new LayoutAnchorablePane(sql)
                }
            };

            var leftColumn = new LayoutPanel
            {
                Orientation = Orientation.Vertical,
                Children =
                {
                    queryGroup,
                    new LayoutAnchorablePane(results)
                }
            };

            var inspectorPane = new LayoutAnchorablePane
            {
                Children = { inspector, saved, stats }
            };

            var rightSidebar = new LayoutAnchorablePaneGroup
            {
                Orientation = Orientation.Vertical,
                Children =
                {
                    inspectorPane,
                    new LayoutAnchorablePane(dateConv)
                }
            };

            var rootPanel = new LayoutPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    leftColumn,
                    rightSidebar
                }
            };

            var root = new LayoutRoot { RootPanel = rootPanel };
            return (root, search, sql, results, inspector, saved, stats, dateConv);
        }

        [Fact]
        public void DetermineSmartAutoHideSide_DefaultLayout_PinsQueryPanelsToTopAndSidebarToRight()
        {
            var (_, search, sql, results, inspector, saved, stats, dateConv) = BuildDefaultLayout();

            Assert.Equal(AnchorSide.Top, WorkspaceDockingHelper.DetermineSmartAutoHideSide(search));
            Assert.Equal(AnchorSide.Top, WorkspaceDockingHelper.DetermineSmartAutoHideSide(sql));
            Assert.Equal(AnchorSide.Bottom, WorkspaceDockingHelper.DetermineSmartAutoHideSide(results));

            Assert.Equal(AnchorSide.Right, WorkspaceDockingHelper.DetermineSmartAutoHideSide(inspector));
            Assert.Equal(AnchorSide.Right, WorkspaceDockingHelper.DetermineSmartAutoHideSide(saved));
            Assert.Equal(AnchorSide.Right, WorkspaceDockingHelper.DetermineSmartAutoHideSide(stats));
            Assert.Equal(AnchorSide.Right, WorkspaceDockingHelper.DetermineSmartAutoHideSide(dateConv));
        }

        [Fact]
        public void PinAnchorableToSide_MovesSearchCriteriaToTopSideWithComfortableHeightAndUnpinsCleanly()
        {
            var (root, search, _, _, _, _, _, _) = BuildDefaultLayout();

            WorkspaceDockingHelper.PinAnchorableToSide(root, search, AnchorSide.Top, minWidth: 681, minHeight: 170);

            Assert.True(search.IsAutoHidden);
            Assert.Equal(AnchorSide.Top, WorkspaceDockingHelper.GetCurrentAutoHideSide(root, search));
            Assert.Contains(root.TopSide.Children, g => g.Children.Contains(search));
            Assert.Empty(root.LeftSide.Children);
            Assert.True(search.AutoHideHeight >= 220);

            // Unpin via ToggleAutoHide restores back to docked RootPanel
            search.ToggleAutoHide();
            Assert.False(search.IsAutoHidden);
            Assert.Null(WorkspaceDockingHelper.GetCurrentAutoHideSide(root, search));
            Assert.Contains(search, root.RootPanel.Descendents().OfType<LayoutAnchorable>());
        }

        [Fact]
        public void PinAnchorableToSide_AlreadyAutoHiddenOnLeft_MovesDirectlyToTop()
        {
            var (root, search, _, _, _, _, _, _) = BuildDefaultLayout();

            WorkspaceDockingHelper.PinAnchorableToSide(root, search, AnchorSide.Left);
            Assert.Equal(AnchorSide.Left, WorkspaceDockingHelper.GetCurrentAutoHideSide(root, search));
            Assert.Single(root.LeftSide.Children);

            WorkspaceDockingHelper.PinAnchorableToSide(root, search, AnchorSide.Top, minHeight: 200);
            Assert.Equal(AnchorSide.Top, WorkspaceDockingHelper.GetCurrentAutoHideSide(root, search));
            Assert.Empty(root.LeftSide.Children);
            Assert.Single(root.TopSide.Children);
        }

        [Fact]
        public void GroupAnchorableWithTarget_MergesSeparatedPanelsIntoSameBottomTabPane()
        {
            var (root, _, _, _, inspector, saved, stats, _) = BuildDefaultLayout();

            // Separate SavedQueries into its own edge pane
            WorkspaceDockingHelper.DockAnchorableToEdge(root, saved, AnchorSide.Left);
            Assert.NotSame(inspector.Parent, saved.Parent);

            // Group SavedQueries back with RowInspector -> restores shared tabbed pane
            WorkspaceDockingHelper.GroupAnchorableWithTarget(saved, inspector);

            Assert.Same(inspector.Parent, saved.Parent);
            Assert.Same(stats.Parent, saved.Parent);
            Assert.IsType<LayoutAnchorablePane>(saved.Parent);
            Assert.True(saved.IsSelected);
            Assert.True(saved.IsActive);
        }

        [Theory]
        [InlineData(AnchorSide.Top, Orientation.Vertical, true)]
        [InlineData(AnchorSide.Bottom, Orientation.Vertical, false)]
        [InlineData(AnchorSide.Left, Orientation.Horizontal, true)]
        [InlineData(AnchorSide.Right, Orientation.Horizontal, false)]
        public void DockAnchorableToEdge_DocksPanelToRequestedOuterEdge(
            AnchorSide side,
            Orientation expectedRootOrientation,
            bool expectFirstChild)
        {
            var (root, _, sql, _, _, _, _, _) = BuildDefaultLayout();

            WorkspaceDockingHelper.DockAnchorableToEdge(root, sql, side, dockSize: 240);

            Assert.Equal(expectedRootOrientation, root.RootPanel.Orientation);
            var edgePane = Assert.IsType<LayoutAnchorablePane>(
                expectFirstChild ? root.RootPanel.Children.First() : root.RootPanel.Children.Last());
            Assert.Contains(sql, edgePane.Children);
            Assert.True(sql.IsSelected);
        }
    }
}

