using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Wagenheimer.PackageHub.Editor
{
    public class PackageHubWindow : EditorWindow
    {
        public enum Tab
        {
            Installed = 0,
            ExploreCatalog = 1,
            About = 2,
            Settings = 3
        }

        private const string PackageJsonPath = "Packages/com.wagenheimer.packagehub/package.json";
        private const float MinWindowWidth = 760f;
        private const float MinWindowHeight = 560f;
        private const float DefaultWindowWidth = 920f;
        private const float DefaultWindowHeight = 660f;

        // Serialized so the tab and filters survive domain reloads (e.g. right after installing a package).
        [SerializeField] private Tab _currentTab = Tab.Installed;
        [SerializeField] private string _searchFilter = "";
        [SerializeField] private string _selectedCategory = "All";
        [SerializeField] private bool _onlyUpdates;
        [SerializeField] private bool _installedSectionExpanded;

        private ScrollView _listScroll;
        private bool _listIsInstalledTab;
        private TextField _searchField;
        private Label _searchPlaceholder;
        private Button _searchClearButton;
        private Label _resultCountLabel;
        private List<PackageItem> _allPackages = new List<PackageItem>();
        private bool _isCheckingAll = false;
        private string _targetPackageFocus = null;
        private string _hubVersion = "1.5.1";
        private bool _migrationBannerDismissed;

        private VisualElement _contentContainer;
        private Button[] _tabButtons;
        private VisualElement _headerContainer;
        private VisualElement _metricsContainer;

        private static readonly string[] SpinnerFrames = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
        private int _spinnerIndex = 0;
        private double _lastSpinnerTick = 0;
        private float _indeterminatePulse = 20f;
        private bool _pulseDirection = true;

        private Label _headerProgressStatus;
        private Label _headerProgressPercent;
        private VisualElement _headerProgressFill;

        // Tools ▸ Wagenheimer layout (Unity draws a separator when priorities jump by 11+):
        //   0-1   Package Hub, Package Updates Progress
        //   20-31 one submenu per package, alphabetical (each package's lowest item sits on its slot)
        //   50-51 website / GitHub links
        //   70    Check for Updates (last)
        [MenuItem("Tools/Wagenheimer/Package Hub...", priority = 0)]
        public static void ShowWindow() => OpenHub();
        public static PackageHubWindow Open() => OpenHub();

        [MenuItem("Window/Wagenheimer/Package Hub", priority = 200)]
        public static void ShowWindowAlt() => ShowWindow();

        [MenuItem("Tools/Wagenheimer/Check for Updates...", priority = 70)]
        public static void CheckForUpdatesMenu()
        {
            var win = OpenHub();
            win.CheckAllUpdates();
        }

        [MenuItem("Tools/Wagenheimer/Package Updates Progress...", priority = 1)]
        public static void ShowUpdatesProgressMenu()
        {
            PackageUpdateProgressWindow.ShowWindow(true);
        }

        [MenuItem("Tools/Wagenheimer/Visit wagenheimer.com ↗", priority = 50)]
        public static void OpenWebsiteMenu()
        {
            Application.OpenURL("https://wagenheimer.com");
        }

        [MenuItem("Tools/Wagenheimer/GitHub Repositories ↗", priority = 51)]
        public static void OpenGitHubMenu()
        {
            Application.OpenURL("https://github.com/wagenheimer");
        }

        public static void OpenToPackage(string packageId)
        {
            var win = OpenHub();
            win._targetPackageFocus = packageId;
            win._currentTab = Tab.Installed;
            win.RefreshPackages(true);
        }

        private static PackageHubWindow OpenHub()
        {
            var win = GetWindow<PackageHubWindow>("Wagenheimer Hub");
            win.minSize = new Vector2(MinWindowWidth, MinWindowHeight);
            win.Show();
            win.Focus();
            EnsureWindowOnScreen(win);
            return win;
        }

        private static void EnsureWindowOnScreen(EditorWindow window)
        {
            Rect host;
            try
            {
                host = EditorGUIUtility.GetMainWindowPosition();
            }
            catch
            {
                return;
            }

            if (host.width < 1f || host.height < 1f)
                return;

            var rect = window.position;

            var degenerate = float.IsNaN(rect.x) || float.IsNaN(rect.y) ||
                             float.IsInfinity(rect.x) || float.IsInfinity(rect.y) ||
                             rect.width < 50f || rect.height < 50f;

            const float margin = 40f;
            var overlaps = rect.xMax > host.x + margin &&
                           rect.yMax > host.y + margin &&
                           rect.x < host.xMax - margin &&
                           rect.y < host.yMax - margin;

            if (!degenerate && overlaps)
                return;

            var width = degenerate ? DefaultWindowWidth : rect.width;
            var height = degenerate ? DefaultWindowHeight : rect.height;

            width = Mathf.Clamp(width, MinWindowWidth, Mathf.Max(MinWindowWidth, host.width - 40f));
            height = Mathf.Clamp(height, MinWindowHeight, Mathf.Max(MinWindowHeight, host.height - 40f));

            window.position = new Rect(
                Mathf.Round(host.x + (host.width - width) * 0.5f),
                Mathf.Round(host.y + (host.height - height) * 0.5f),
                Mathf.Round(width),
                Mathf.Round(height));
        }

        private void OnEnable()
        {
            PackageInstaller.OnInstallStateChanged += HandleInstallStateChanged;
            GoogleDependencyManager.OnDependenciesChanged += HandleDependenciesChanged;
            EditorApplication.update += OnEditorUpdate;

            LoadPackageVersion();
            try
            {
                RefreshPackages(false);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Wagenheimer Package Hub] Package discovery failed: {e.Message}");
                _allPackages = new List<PackageItem>();
            }
        }

        private void OnDisable()
        {
            PackageInstaller.OnInstallStateChanged -= HandleInstallStateChanged;
            GoogleDependencyManager.OnDependenciesChanged -= HandleDependenciesChanged;
            EditorApplication.update -= OnEditorUpdate;
        }

        private void HandleInstallStateChanged()
        {
            var session = PackageUpdateSession.GetCurrentSession();
            if (session != null && session.IsFinished)
            {
                RefreshPackages(false);
            }
            RebuildHeader();
            RebuildMetrics();
            RenderActiveTab();
        }

        /// <summary>Rebuilds the banner/metrics when a Google migration (or any dependency change) finishes.</summary>
        private void HandleDependenciesChanged()
        {
            if (_headerContainer == null) return;
            RebuildHeader();
            RebuildMetrics();
            RenderActiveTab();
        }

        private void OnEditorUpdate()
        {
            var isBusy = PackageInstaller.IsBusy;
            if (!isBusy && !_isCheckingAll)
                return;

            var time = EditorApplication.timeSinceStartup;
            if (time - _lastSpinnerTick < 0.08) // 12.5 fps smooth braille animation
                return;

            _lastSpinnerTick = time;
            _spinnerIndex = (_spinnerIndex + 1) % SpinnerFrames.Length;
            var spinner = SpinnerFrames[_spinnerIndex];

            // Animate indeterminate pulse width
            if (_pulseDirection)
            {
                _indeterminatePulse += 3f;
                if (_indeterminatePulse >= 90f) _pulseDirection = false;
            }
            else
            {
                _indeterminatePulse -= 3f;
                if (_indeterminatePulse <= 15f) _pulseDirection = true;
            }

            // 1. Live update header progress bar without full rebuild
            if (_headerProgressStatus != null)
            {
                if (_isCheckingAll)
                {
                    _headerProgressStatus.text = $"{spinner} Checking remote package versions on GitHub...";
                    if (_headerProgressPercent != null) _headerProgressPercent.text = "Scanning...";
                    if (_headerProgressFill != null)
                    {
                        _headerProgressFill.style.width = Length.Percent(_indeterminatePulse);
                        _headerProgressFill.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColAccent);
                    }
                }
                else if (isBusy)
                {
                    var op = PackageInstaller.CurrentOperationTitle ?? "Installing package via UPM...";
                    _headerProgressStatus.text = $"{spinner} {op}";
                    if (PackageInstaller.BatchTotalCount > 0)
                    {
                        var pct = (int)(PackageInstaller.BatchProgress * 100f);
                        if (_headerProgressPercent != null)
                        {
                            _headerProgressPercent.text = $"{pct}% ({PackageInstaller.BatchCompletedCount}/{PackageInstaller.BatchTotalCount})";
                        }
                        if (_headerProgressFill != null)
                        {
                            _headerProgressFill.style.width = Length.Percent(Mathf.Max(5f, PackageInstaller.BatchProgress * 100f));
                            _headerProgressFill.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColAmber);
                        }
                    }
                    else
                    {
                        if (_headerProgressPercent != null) _headerProgressPercent.text = "Resolving UPM git...";
                        if (_headerProgressFill != null)
                        {
                            _headerProgressFill.style.width = Length.Percent(_indeterminatePulse);
                            _headerProgressFill.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColAmber);
                        }
                    }
                }
            }

            // 2. Live update busy labels and buttons in active cards
            if (_contentContainer != null)
            {
                var busyBadges = _contentContainer.Query<Label>(className: "hub-badge-busy").ToList();
                foreach (var b in busyBadges)
                {
                    b.text = $"{spinner} INSTALLING...";
                }

                var busyButtons = _contentContainer.Query<Button>(className: "hub-btn-busy").ToList();
                foreach (var btn in busyButtons)
                {
                    PackageHubUIStyle.ApplyIconText(btn, $"{spinner} Installing...");
                }
            }
        }

        private void CreateGUI()
        {
            rootVisualElement.Clear();
            rootVisualElement.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColBgDark);
            PackageHubUIStyle.Apply(rootVisualElement);

            var root = new VisualElement();
            root.AddToClassList("hub-root");
            root.style.flexGrow = 1;
            root.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColBgDark);
            root.style.paddingTop = 12;
            root.style.paddingBottom = 12;
            root.style.paddingLeft = 16;
            root.style.paddingRight = 16;

            // 1. Header Banner
            _headerContainer = new VisualElement();
            _headerContainer.AddToClassList("hub-header-container");
            _headerContainer.style.flexShrink = 0;
            root.Add(_headerContainer);
            RebuildHeader();

            // 2. Metrics Counter Bar
            _metricsContainer = new VisualElement();
            _metricsContainer.AddToClassList("hub-metrics-container");
            _metricsContainer.style.flexShrink = 0;
            _metricsContainer.style.minHeight = 58;
            _metricsContainer.style.marginBottom = 12;
            root.Add(_metricsContainer);
            RebuildMetrics();

            // 3. Tab Bar
            var tabToolbar = new VisualElement();
            tabToolbar.AddToClassList("hub-tab-bar");
            tabToolbar.style.flexDirection = FlexDirection.Row;
            tabToolbar.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            tabToolbar.style.borderTopWidth = 1;
            tabToolbar.style.borderBottomWidth = 1;
            tabToolbar.style.borderLeftWidth = 1;
            tabToolbar.style.borderRightWidth = 1;
            tabToolbar.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            tabToolbar.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            tabToolbar.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            tabToolbar.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            tabToolbar.style.SetRadius(7);
            tabToolbar.style.paddingTop = 3;
            tabToolbar.style.paddingBottom = 3;
            tabToolbar.style.paddingLeft = 3;
            tabToolbar.style.paddingRight = 3;
            tabToolbar.style.marginBottom = 12;
            tabToolbar.style.flexShrink = 0;

            var installedCount = _allPackages.Count(p => p.IsInstalled);
            var catalogCount = _allPackages.Count;

            var tabNames = new[]
            {
                $"Installed Packages ({installedCount})",
                $"Explore Catalog ({catalogCount})",
                "About Cezar Wagenheimer & Ecosystem",
                "Settings & Maintenance"
            };

            _tabButtons = new Button[tabNames.Length];
            for (var i = 0; i < tabNames.Length; i++)
            {
                var tabIndex = (Tab)i;
                var btn = new Button(() => SwitchTab(tabIndex))
                {
                    text = tabNames[i]
                };
                btn.AddToClassList("hub-tab-btn");
                btn.style.flexGrow = 1;
                btn.style.height = 30;
                btn.style.borderTopWidth = 0;
                btn.style.borderBottomWidth = 0;
                btn.style.borderLeftWidth = 0;
                btn.style.borderRightWidth = 0;
                btn.style.SetRadius(5);
                btn.style.backgroundColor = new StyleColor(Color.clear);
                btn.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
                btn.style.fontSize = 11.5f;
                btn.style.unityFontStyleAndWeight = FontStyle.Bold;
                btn.style.marginLeft = 2;
                btn.style.marginRight = 2;
                _tabButtons[i] = btn;
                tabToolbar.Add(btn);
            }
            root.Add(tabToolbar);

            // 4. Dynamic Content Area
            _contentContainer = new VisualElement();
            _contentContainer.AddToClassList("hub-content-container");
            _contentContainer.style.flexGrow = 1;
            root.Add(_contentContainer);

            // 5. Footer
            root.Add(BuildFooter());

            rootVisualElement.Add(root);

            // Ctrl+F / Cmd+F jumps to the search box on the package tabs.
            rootVisualElement.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode != KeyCode.F || !(evt.ctrlKey || evt.commandKey)) return;
                FocusSearchField();
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);

            RenderActiveTab();
        }

        public void SwitchTab(Tab tab)
        {
            _currentTab = tab;
            RenderActiveTab();
        }

        private void RebuildHeader()
        {
            if (_headerContainer == null) return;
            _headerContainer.Clear();

            var updateCount = _allPackages.Count(p => p.IsInstalled && p.HasUpdate);
            var spinner = SpinnerFrames[_spinnerIndex % SpinnerFrames.Length];

            var header = PackageHubUIStyle.CreateHeader(
                "WAGENHEIMER PACKAGE HUB",
                "Central Ecosystem Package Manager, Diagnostics & Dashboard Center",
                _hubVersion,
                CheckAllUpdates,
                UpdateAllOutdated,
                updateCount,
                _isCheckingAll,
                spinner,
                out _headerProgressStatus,
                out _headerProgressPercent,
                out _headerProgressFill
            );
            _headerContainer.Add(header);

            var googleDiag = GoogleDependencyManager.Detect();
            if (googleDiag.NeedsMigration && !_migrationBannerDismissed)
            {
                _headerContainer.Add(BuildGoogleMigrationBanner(googleDiag));
            }
        }

        private VisualElement BuildGoogleMigrationBanner(GoogleDependencyManager.Diagnosis diag)
        {
            var banner = new VisualElement();
            banner.style.marginTop = 14;
            banner.style.marginBottom = 14;
            banner.style.paddingTop = 12;
            banner.style.paddingBottom = 12;
            banner.style.paddingLeft = 18;
            banner.style.paddingRight = 16;
            banner.style.backgroundColor = new StyleColor(new Color(0.25f, 0.16f, 0.04f, 0.95f));
            banner.style.borderTopWidth = 1;
            banner.style.borderBottomWidth = 1;
            banner.style.borderLeftWidth = 1;
            banner.style.borderRightWidth = 1;
            banner.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColAmber);
            banner.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColAmber);
            banner.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColAmber);
            banner.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColAmber);
            banner.style.SetRadius(7);
            // Stack text and actions vertically. Keeping them side by side with flex-basis: 0
            // collapsed the text column's height on some Unity versions, drawing the title and
            // subtitle on top of each other (and on top of the buttons).
            banner.style.flexDirection = FlexDirection.Column;
            banner.style.alignItems = Align.Stretch;
            banner.style.justifyContent = Justify.FlexStart;

            var textCol = new VisualElement();
            textCol.style.flexDirection = FlexDirection.Column;
            textCol.style.flexGrow = 1;
            textCol.style.flexShrink = 1;
            textCol.style.marginRight = 0;
            textCol.style.marginBottom = 10;

            var title = PackageHubUIStyle.CreateIconLabel("⚠️ Google & EDM4U: Migration Recommended");
            title.style.fontSize = 12.5f;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.color = new StyleColor(PackageHubUIStyle.ColAmber);
            title.style.whiteSpace = WhiteSpace.Normal;

            var sub = new Label("RateControl is installed. Migrating Google dependencies to clean official Git URLs removes Scoped Registries and eliminates Unity 'unverified package' warnings.");
            sub.style.fontSize = 10.5f;
            sub.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            sub.style.marginTop = 2;
            sub.style.whiteSpace = WhiteSpace.Normal;
            sub.style.flexShrink = 1;

            textCol.Add(title);
            textCol.Add(sub);
            banner.Add(textCol);

            var btnRow = new VisualElement();
            btnRow.style.flexDirection = FlexDirection.Row;
            btnRow.style.flexWrap = Wrap.Wrap;
            btnRow.style.flexShrink = 0;
            btnRow.style.justifyContent = Justify.FlexEnd;
            btnRow.style.marginTop = 0;
            btnRow.style.marginLeft = 0;

            var btnMigrate = PackageHubUIStyle.CreateButton("⚡ Migrate to Clean Git", "hub-btn-warning", () =>
            {
                if (EditorUtility.DisplayDialog("Migrate Google Dependencies",
                    "This will configure EDM4U, Play Common, Play Core, and Play Review directly via official Git repositories and remove Scoped Registries that cause Unity 'unverified package' warnings.\n\nProceed?",
                    "Migrate Now", "Cancel"))
                {
                    GoogleDependencyManager.MigrateToRecommended(true, (success, msg) =>
                    {
                        if (success)
                        {
                            EditorUtility.DisplayDialog("Migration Complete", "Google dependencies migrated successfully! Unity is now resolving packages via Git.", "OK");
                            RefreshPackages(true);
                            RebuildHeader();
                            RebuildMetrics();
                            RenderActiveTab();
                        }
                        else
                        {
                            EditorUtility.DisplayDialog("Migration Error", $"Could not complete migration: {msg}", "OK");
                        }
                    });
                }
            });
            btnMigrate.style.height = 30;

            var btnDetails = PackageHubUIStyle.CreateButton("Details", "hub-btn-secondary", () =>
            {
                var issues = string.Join("\n• ", diag.Issues);
                EditorUtility.DisplayDialog("Google Dependencies Diagnosis", $"Status:\n• {issues}\n\nRecommended: Use official Git repositories to avoid Unity unverified package warnings.", "OK");
            });
            btnDetails.style.height = 30;
            btnDetails.style.marginLeft = 6;

            var btnDismiss = PackageHubUIStyle.CreateButton("Dismiss", "hub-btn-secondary", () =>
            {
                _migrationBannerDismissed = true;
                RebuildHeader();
            });
            btnDismiss.style.height = 30;
            btnDismiss.style.marginLeft = 6;

            btnRow.Add(btnMigrate);
            btnRow.Add(btnDetails);
            btnRow.Add(btnDismiss);
            banner.Add(btnRow);

            return banner;
        }

        private void RebuildMetrics()
        {
            if (_metricsContainer == null) return;
            _metricsContainer.Clear();

            var installedCount = _allPackages.Count(p => p.IsInstalled);
            var totalCount = _allPackages.Count;
            var updateCount = _allPackages.Count(p => p.IsInstalled && p.HasUpdate);
            var upToDateCount = installedCount - updateCount;
            var dashboards = PackageDashboardLauncher.GetInstalledDashboards(_allPackages);

            var row = new VisualElement();
            row.AddToClassList("hub-metrics-row");
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexShrink = 0;
            row.style.minHeight = 58;
            row.style.height = 58;
            row.style.marginBottom = 12;

            // Installed card -> Installed tab, unfiltered
            var instCard = PackageHubUIStyle.CreateMetricCard("Installed in Project", $"{installedCount} / {totalCount}", out var instVal);
            instVal.style.color = new StyleColor(PackageHubUIStyle.ColAccent);
            MakeMetricClickable(instCard, "Show installed packages", () => ShowFiltered(Tab.Installed, false));
            row.Add(instCard);

            // Up to Date card
            var upCard = PackageHubUIStyle.CreateMetricCard("Up to Date", upToDateCount.ToString(), out var upVal);
            upVal.style.color = new StyleColor(PackageHubUIStyle.ColGreen);
            MakeMetricClickable(upCard, "Show installed packages", () => ShowFiltered(Tab.Installed, false));
            row.Add(upCard);

            // Updates Available card -> Installed tab filtered to outdated packages
            var updCard = PackageHubUIStyle.CreateMetricCard("Updates Available", updateCount.ToString(), out var upAvailVal);
            if (updateCount > 0)
                upAvailVal.style.color = new StyleColor(PackageHubUIStyle.ColAmber);
            else
                upAvailVal.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            if (updateCount > 0)
                MakeMetricClickable(updCard, "Show only packages with updates", () => ShowFiltered(Tab.Installed, true));
            row.Add(updCard);

            // Not installed -> catalog
            var notInstalled = totalCount - installedCount;
            var availCard = PackageHubUIStyle.CreateMetricCard("Available to Install", notInstalled.ToString(), out var availVal);
            availVal.style.color = new StyleColor(notInstalled > 0 ? new Color(0.65f, 0.55f, 0.98f) : PackageHubUIStyle.ColTextMuted);
            MakeMetricClickable(availCard, "Explore packages not installed yet", () => ShowFiltered(Tab.ExploreCatalog, false));
            row.Add(availCard);

            // Dashboards Ready card
            var dashCard = PackageHubUIStyle.CreateMetricCard("Dashboards Ready", $"{dashboards.Count} Active", out var dashVal);
            dashCard.style.marginRight = 0;
            dashVal.style.color = new StyleColor(new Color(0.65f, 0.55f, 0.98f));
            MakeMetricClickable(dashCard, "Show the quick launch dashboards", () => ShowFiltered(Tab.Installed, false));
            row.Add(dashCard);

            _metricsContainer.Add(row);
        }

        private static void MakeMetricClickable(VisualElement card, string tooltip, Action onClick)
        {
            card.AddToClassList("hub-metric-card--clickable");
            card.tooltip = tooltip;
            card.RegisterCallback<ClickEvent>(_ => onClick());

            // Inline styles beat USS :hover, so the hover highlight is applied from code.
            card.RegisterCallback<PointerEnterEvent>(_ => SetMetricHighlight(card, true));
            card.RegisterCallback<PointerLeaveEvent>(_ => SetMetricHighlight(card, false));
        }

        private static void SetMetricHighlight(VisualElement card, bool on)
        {
            var border = new StyleColor(on ? PackageHubUIStyle.ColAccent : PackageHubUIStyle.ColCardBorder);
            card.style.borderTopColor = border;
            card.style.borderBottomColor = border;
            card.style.borderLeftColor = border;
            card.style.borderRightColor = border;
            card.style.backgroundColor = new StyleColor(on ? new Color(0.14f, 0.16f, 0.22f) : PackageHubUIStyle.ColCardBg);
        }

        private void ShowFiltered(Tab tab, bool onlyUpdates)
        {
            ClearFilters();
            _onlyUpdates = onlyUpdates;
            _targetPackageFocus = null;
            SwitchTab(tab);
        }

        private void RenderActiveTab()
        {
            if (_contentContainer == null) return;
            _contentContainer.Clear();

            // Update tab button highlights
            if (_tabButtons != null)
            {
                var installedCount = _allPackages.Count(p => p.IsInstalled);
                var catalogCount = _allPackages.Count;

                _tabButtons[0].text = $"Installed Packages ({installedCount})";
                _tabButtons[1].text = $"Explore Catalog ({catalogCount})";

                for (var i = 0; i < _tabButtons.Length; i++)
                {
                    if (i == (int)_currentTab)
                    {
                        _tabButtons[i].AddToClassList("hub-tab-btn--active");
                        _tabButtons[i].style.backgroundColor = new StyleColor(new Color(0.15f, 0.39f, 0.92f));
                        _tabButtons[i].style.color = new StyleColor(Color.white);
                    }
                    else
                    {
                        _tabButtons[i].RemoveFromClassList("hub-tab-btn--active");
                        _tabButtons[i].style.backgroundColor = new StyleColor(Color.clear);
                        _tabButtons[i].style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
                    }
                }
            }

            switch (_currentTab)
            {
                case Tab.Installed:
                    _contentContainer.Add(BuildInstalledView());
                    break;
                case Tab.ExploreCatalog:
                    _contentContainer.Add(BuildCatalogView());
                    break;
                case Tab.About:
                    _contentContainer.Add(BuildAboutView());
                    break;
                case Tab.Settings:
                    _contentContainer.Add(BuildSettingsView());
                    break;
            }
        }

        #region Package List Views (Installed / Explore Catalog)

        private const string AllCategories = "All";

        private VisualElement BuildInstalledView() => BuildPackageListView(isInstalledTab: true);

        private VisualElement BuildCatalogView() => BuildPackageListView(isInstalledTab: false);

        /// <summary>
        /// Search bar on top, list below. Typing only repopulates the list (<see cref="PopulatePackageList"/>),
        /// so the search field keeps its focus; chip clicks rebuild the whole tab.
        /// </summary>
        private VisualElement BuildPackageListView(bool isInstalledTab)
        {
            var container = new VisualElement();
            container.style.flexGrow = 1;

            _listIsInstalledTab = isInstalledTab;
            var basePackages = GetTabBasePackages(isInstalledTab);

            // A category picked on the other tab may have no packages here: fall back to All.
            if (_selectedCategory != AllCategories &&
                !basePackages.Any(p => string.Equals(p.Category, _selectedCategory, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedCategory = AllCategories;
            }
            if (!basePackages.Any(p => p.HasUpdate)) _onlyUpdates = false;

            container.Add(BuildSearchFilterBar(isInstalledTab, basePackages));

            _listScroll = new ScrollView(ScrollViewMode.Vertical);
            _listScroll.AddToClassList("hub-package-list");
            _listScroll.style.flexGrow = 1;
            container.Add(_listScroll);

            PopulatePackageList();
            return container;
        }

        private List<PackageItem> GetTabBasePackages(bool isInstalledTab) =>
            isInstalledTab ? _allPackages.Where(p => p.IsInstalled).ToList() : _allPackages.ToList();

        private bool IsSearchActive => !string.IsNullOrWhiteSpace(_searchFilter);

        private bool IsFilterActive =>
            IsSearchActive || _selectedCategory != AllCategories || (_listIsInstalledTab && _onlyUpdates);

        /// <summary>Every whitespace-separated word must appear in the name, id, description, category or dashboard title.</summary>
        private bool MatchesSearch(PackageItem p)
        {
            if (!IsSearchActive) return true;

            var haystack = $"{p.DisplayName} {p.PackageId} {p.Description} {p.Category}";
            var dash = PackageDashboardLauncher.GetDashboardInfo(p.PackageId);
            if (dash != null) haystack += " " + dash.PrimaryTitle;

            var tokens = _searchFilter.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            return tokens.All(t => haystack.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private bool MatchesCategory(PackageItem p) =>
            _selectedCategory == AllCategories ||
            string.Equals(p.Category, _selectedCategory, StringComparison.OrdinalIgnoreCase);

        private List<PackageItem> GetFilteredPackages(bool isInstalledTab)
        {
            var list = GetTabBasePackages(isInstalledTab).Where(MatchesSearch).Where(MatchesCategory);
            if (isInstalledTab && _onlyUpdates) list = list.Where(p => p.HasUpdate);
            return list.ToList();
        }

        private void ClearFilters()
        {
            _searchFilter = "";
            _selectedCategory = AllCategories;
            _onlyUpdates = false;
        }

        private void PopulatePackageList()
        {
            if (_listScroll == null) return;
            _listScroll.Clear();

            var total = GetTabBasePackages(_listIsInstalledTab).Count;
            var filtered = GetFilteredPackages(_listIsInstalledTab);
            UpdateSearchChrome(filtered.Count, total);

            if (_listIsInstalledTab) PopulateInstalledList(filtered);
            else PopulateCatalogList(filtered);

            ScrollToFocusedPackage();
        }

        private void PopulateInstalledList(List<PackageItem> filtered)
        {
            // Quick launch is not filtered, so it only shows on the unfiltered list (and scrolls away with it).
            if (!IsFilterActive)
            {
                var quickBar = BuildQuickLaunchBar();
                if (quickBar != null) _listScroll.Add(quickBar);
            }

            if (filtered.Count == 0)
            {
                var anyInstalled = _allPackages.Any(p => p.IsInstalled);
                _listScroll.Add(BuildEmptyState(
                    anyInstalled
                        ? "No installed packages match the current search or filters."
                        : "No Wagenheimer packages are installed in this project yet.",
                    offerCatalog: true));
                return;
            }

            foreach (var item in filtered.OrderByDescending(p => p.HasUpdate).ThenBy(p => p.DisplayName))
            {
                _listScroll.Add(BuildPackageCard(item, isInstalledTab: true));
            }
        }

        /// <summary>
        /// Catalog in three sections: suggested (pairs with what is installed), available, and a compact,
        /// collapsible list of what is already installed — so it is obvious what can still be added.
        /// </summary>
        private void PopulateCatalogList(List<PackageItem> filtered)
        {
            if (filtered.Count == 0)
            {
                _listScroll.Add(BuildEmptyState("No packages match the current search or filters.", offerCatalog: false));
                return;
            }

            var suggestions = PackageCatalog.GetSuggestions(_allPackages);
            var notInstalled = filtered.Where(p => !p.IsInstalled).ToList();
            var suggested = notInstalled
                .Where(p => suggestions.ContainsKey(p.PackageId))
                .OrderByDescending(p => suggestions[p.PackageId].Count)
                .ThenBy(p => p.DisplayName)
                .ToList();
            var available = notInstalled
                .Except(suggested)
                .OrderBy(p => p.Category)
                .ThenBy(p => p.DisplayName)
                .ToList();
            var installed = filtered.Where(p => p.IsInstalled).OrderBy(p => p.DisplayName).ToList();

            if (suggested.Count > 0)
            {
                _listScroll.Add(BuildSectionHeader("💡 Suggested for this project",
                    "Pairs with packages you already use", suggested.Count, PackageHubUIStyle.ColAmber));
                foreach (var item in suggested)
                {
                    var reason = "Pairs with " + string.Join(", ", suggestions[item.PackageId]);
                    _listScroll.Add(BuildPackageCard(item, isInstalledTab: false, suggestionReason: reason));
                }
            }

            if (available.Count > 0)
            {
                _listScroll.Add(BuildSectionHeader(suggested.Count > 0 ? "📦 More packages" : "📦 Available to install",
                    "Not installed in this project", available.Count, PackageHubUIStyle.ColAccent));
                foreach (var item in available)
                {
                    _listScroll.Add(BuildPackageCard(item, isInstalledTab: false));
                }
            }

            if (notInstalled.Count == 0 && !IsFilterActive)
            {
                _listScroll.Add(BuildEmptyState("🎉 Every Wagenheimer package is already installed in this project.", offerCatalog: false));
            }

            if (installed.Count > 0)
            {
                // While searching, matches among installed packages are always shown.
                var expanded = _installedSectionExpanded || IsFilterActive;
                Button toggle = null;
                if (!IsFilterActive)
                {
                    toggle = PackageHubUIStyle.CreateButton(expanded ? "Hide" : "Show", "hub-btn-secondary", () =>
                    {
                        _installedSectionExpanded = !_installedSectionExpanded;
                        PopulatePackageList();
                    });
                    toggle.style.paddingTop = 3;
                    toggle.style.paddingBottom = 3;
                    toggle.style.fontSize = 10;
                }

                _listScroll.Add(BuildSectionHeader("✓ Already installed",
                    expanded ? null : "Collapsed — manage them in the Installed tab",
                    installed.Count, PackageHubUIStyle.ColGreen, toggle));

                if (expanded)
                {
                    foreach (var item in installed)
                    {
                        _listScroll.Add(BuildInstalledCompactRow(item));
                    }
                }
            }
        }

        private void ScrollToFocusedPackage()
        {
            if (string.IsNullOrEmpty(_targetPackageFocus) || _listScroll == null) return;

            var target = _listScroll.Query<VisualElement>(className: "hub-card")
                .Where(e => e.userData is string id &&
                            string.Equals(id, _targetPackageFocus, StringComparison.OrdinalIgnoreCase))
                .First();
            if (target == null) return;

            // Layout is not resolved yet on the frame the list is built.
            _listScroll.schedule.Execute(() => _listScroll.ScrollTo(target)).StartingIn(50);
        }

        private VisualElement BuildSectionHeader(string title, string subtitle, int count, Color accent, Button trailing = null)
        {
            var header = new VisualElement();
            header.AddToClassList("hub-section-header");
            header.style.flexDirection = FlexDirection.Row;
            header.style.alignItems = Align.Center;
            header.style.flexShrink = 0;
            header.style.marginTop = 6;
            header.style.marginBottom = 8;
            header.style.paddingLeft = 2;
            header.style.paddingBottom = 6;
            header.style.borderBottomWidth = 1;
            header.style.borderBottomColor = new StyleColor(new Color(accent.r, accent.g, accent.b, 0.35f));

            var titleEl = PackageHubUIStyle.CreateIconLabel(title);
            titleEl.style.fontSize = 12;
            titleEl.style.unityFontStyleAndWeight = FontStyle.Bold;
            titleEl.style.color = new StyleColor(accent);
            titleEl.style.flexShrink = 0;
            header.Add(titleEl);

            var countBadge = PackageHubUIStyle.CreateBadge(count.ToString(), "hub-badge-neutral");
            countBadge.style.marginLeft = 8;
            header.Add(countBadge);

            if (!string.IsNullOrEmpty(subtitle))
            {
                var sub = new Label(subtitle);
                sub.style.fontSize = 10.5f;
                sub.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
                sub.style.marginLeft = 10;
                sub.style.flexShrink = 1;
                header.Add(sub);
            }

            var spacer = new VisualElement();
            spacer.style.flexGrow = 1;
            header.Add(spacer);

            if (trailing != null) header.Add(trailing);
            return header;
        }

        /// <summary>One line per installed package in the catalog: name, version state and quick actions.</summary>
        private VisualElement BuildInstalledCompactRow(PackageItem item)
        {
            var row = new VisualElement();
            row.AddToClassList("hub-compact-row");
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexWrap = Wrap.Wrap;
            row.style.alignItems = Align.Center;
            row.style.flexShrink = 0;
            row.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            row.style.borderTopWidth = 1;
            row.style.borderBottomWidth = 1;
            row.style.borderLeftWidth = 3;
            row.style.borderRightWidth = 1;
            row.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            row.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            row.style.borderLeftColor = new StyleColor(item.HasUpdate ? PackageHubUIStyle.ColAmber : PackageHubUIStyle.ColGreen);
            row.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            row.style.SetRadius(6);
            row.style.paddingTop = 6;
            row.style.paddingBottom = 6;
            row.style.paddingLeft = 10;
            row.style.paddingRight = 8;
            row.style.marginBottom = 6;

            var name = new Label(item.DisplayName);
            name.style.fontSize = 12;
            name.style.unityFontStyleAndWeight = FontStyle.Bold;
            name.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            name.style.marginRight = 8;
            row.Add(name);

            var cat = new Label(item.Category);
            cat.style.fontSize = 10;
            cat.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            cat.style.marginRight = 8;
            row.Add(cat);

            var version = item.HasUpdate
                ? PackageHubUIStyle.CreateBadge($"v{item.InstalledVersion} ➔ v{item.LatestRemoteVersion}", "hub-badge-update")
                : PackageHubUIStyle.CreateBadge($"v{item.InstalledVersion}", "hub-badge-pass");
            row.Add(version);

            var spacer = new VisualElement();
            spacer.style.flexGrow = 1;
            row.Add(spacer);

            var dashInfo = PackageDashboardLauncher.GetDashboardInfo(item.PackageId);
            if (dashInfo?.PrimaryDashboard != null)
            {
                var openBtn = PackageHubUIStyle.CreateButton("⚡ Open", "hub-btn-dashboard",
                    () => PackageDashboardLauncher.Launch(dashInfo.PrimaryDashboard, item.RepoUrl));
                openBtn.tooltip = $"Launch {dashInfo.PrimaryTitle}";
                StyleCompactButton(openBtn);
                row.Add(openBtn);
            }

            var manageBtn = PackageHubUIStyle.CreateButton("Manage", "hub-btn-secondary", () => FocusInstalledPackage(item.PackageId));
            manageBtn.tooltip = "Show this package in the Installed tab";
            StyleCompactButton(manageBtn);
            manageBtn.style.marginRight = 0;
            row.Add(manageBtn);

            return row;
        }

        private static void StyleCompactButton(Button btn)
        {
            btn.style.paddingTop = 3;
            btn.style.paddingBottom = 3;
            btn.style.paddingLeft = 9;
            btn.style.paddingRight = 9;
            btn.style.fontSize = 10;
            btn.style.marginLeft = 0;
            btn.style.marginRight = 6;
        }

        private void FocusInstalledPackage(string packageId)
        {
            ClearFilters();
            _targetPackageFocus = packageId;
            SwitchTab(Tab.Installed);
        }

        private VisualElement BuildEmptyState(string message, bool offerCatalog)
        {
            var card = new VisualElement();
            card.AddToClassList("hub-card");
            card.style.flexShrink = 0;
            card.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            card.style.SetRadius(8);
            card.style.paddingTop = 20;
            card.style.paddingBottom = 20;
            card.style.marginBottom = 10;
            card.style.alignItems = Align.Center;

            var lbl = PackageHubUIStyle.CreateIconLabel(message);
            lbl.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            card.Add(lbl);

            var buttons = new VisualElement();
            buttons.style.flexDirection = FlexDirection.Row;
            buttons.style.marginTop = 10;

            if (IsFilterActive)
            {
                buttons.Add(PackageHubUIStyle.CreateButton("Clear filters", "hub-btn-secondary", () =>
                {
                    ClearFilters();
                    RenderActiveTab();
                }));
            }

            if (offerCatalog)
            {
                var exploreBtn = PackageHubUIStyle.CreateButton("📦 Explore Catalog", "hub-btn-primary", () => SwitchTab(Tab.ExploreCatalog));
                exploreBtn.style.marginLeft = 6;
                buttons.Add(exploreBtn);
            }

            if (buttons.childCount > 0) card.Add(buttons);
            return card;
        }

        private VisualElement BuildQuickLaunchBar()
        {
            var dashboards = PackageDashboardLauncher.GetInstalledDashboards(_allPackages);
            if (dashboards.Count == 0) return null;

            var quickBar = new VisualElement();
            quickBar.AddToClassList("hub-quickbar");
            quickBar.style.flexShrink = 0;
            quickBar.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            quickBar.style.borderTopWidth = 1;
            quickBar.style.borderBottomWidth = 1;
            quickBar.style.borderLeftWidth = 1;
            quickBar.style.borderRightWidth = 1;
            quickBar.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            quickBar.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            quickBar.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            quickBar.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            quickBar.style.SetRadius(8);
            quickBar.style.paddingTop = 10;
            quickBar.style.paddingBottom = 10;
            quickBar.style.paddingLeft = 14;
            quickBar.style.paddingRight = 14;
            quickBar.style.marginBottom = 12;

            var qHeader = new VisualElement();
            qHeader.AddToClassList("hub-quickbar-header");
            qHeader.style.flexDirection = FlexDirection.Row;
            qHeader.style.alignItems = Align.Center;
            qHeader.style.justifyContent = Justify.SpaceBetween;
            qHeader.style.marginBottom = 8;

            var qTitle = PackageHubUIStyle.CreateIconLabel("⚡ QUICK LAUNCH DASHBOARDS", "hub-quickbar-title");
            qTitle.style.fontSize = 11;
            qTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            qTitle.style.color = new StyleColor(PackageHubUIStyle.ColAccent);
            qHeader.Add(qTitle);

            qHeader.Add(PackageHubUIStyle.CreateBadge($"{dashboards.Count} Ready", "hub-badge-info"));
            quickBar.Add(qHeader);

            var chipRow = new VisualElement();
            chipRow.AddToClassList("hub-quickbar-chips");
            chipRow.style.flexDirection = FlexDirection.Row;
            chipRow.style.flexWrap = Wrap.Wrap;
            chipRow.style.alignItems = Align.Center;

            foreach (var dash in dashboards)
            {
                var chip = new Button(() => PackageDashboardLauncher.Launch(dash.PrimaryDashboard));
                chip.AddToClassList("hub-chip-btn");
                PackageHubUIStyle.ApplyIconText(chip, $"{dash.Icon} {dash.DisplayName}");
                chip.style.backgroundColor = new StyleColor(new Color(0.14f, 0.16f, 0.22f));
                chip.style.borderTopWidth = 1;
                chip.style.borderBottomWidth = 1;
                chip.style.borderLeftWidth = 1;
                chip.style.borderRightWidth = 1;
                chip.style.borderTopColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
                chip.style.borderBottomColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
                chip.style.borderLeftColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
                chip.style.borderRightColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
                chip.style.SetRadius(6);
                chip.style.paddingTop = 6;
                chip.style.paddingBottom = 6;
                chip.style.paddingLeft = 12;
                chip.style.paddingRight = 12;
                chip.style.marginRight = 8;
                chip.style.marginBottom = 6;
                chip.style.fontSize = 11;
                chip.style.unityFontStyleAndWeight = FontStyle.Bold;
                chip.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
                chip.tooltip = $"Open {dash.PrimaryTitle} ({dash.PrimaryDashboard.MenuItemPath})";
                chipRow.Add(chip);
            }

            quickBar.Add(chipRow);
            return quickBar;
        }

        #endregion

        #region Search & Category Filter Component

        /// <summary>
        /// Two rows: a full-width search box (placeholder, Esc / Clear, result count), then wrapping
        /// category chips with per-category counts. The old single row let the chips squeeze the
        /// search field down to nothing and run off the window edge.
        /// </summary>
        private VisualElement BuildSearchFilterBar(bool isInstalledTab, List<PackageItem> basePackages)
        {
            var bar = new VisualElement();
            bar.AddToClassList("hub-search-toolbar");
            bar.style.flexDirection = FlexDirection.Column;
            bar.style.alignItems = Align.Stretch;
            bar.style.flexShrink = 0;
            bar.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            bar.style.borderTopWidth = 1;
            bar.style.borderBottomWidth = 1;
            bar.style.borderLeftWidth = 1;
            bar.style.borderRightWidth = 1;
            bar.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            bar.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            bar.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            bar.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            bar.style.SetRadius(6);
            bar.style.paddingTop = 8;
            bar.style.paddingBottom = 4;
            bar.style.paddingLeft = 10;
            bar.style.paddingRight = 10;
            bar.style.marginBottom = 12;

            bar.Add(BuildSearchRow());
            bar.Add(BuildFilterChipRow(isInstalledTab, basePackages));
            return bar;
        }

        private VisualElement BuildSearchRow()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.marginBottom = 6;

            var box = new VisualElement();
            box.AddToClassList("hub-search-box");
            box.style.flexGrow = 1;
            box.style.flexShrink = 1;
            box.style.minWidth = 160;

            _searchField = new TextField { value = _searchFilter };
            _searchField.AddToClassList("hub-search-field");
            _searchField.style.marginLeft = 0;
            _searchField.style.marginRight = 0;
            _searchField.style.height = 24;
            _searchField.RegisterValueChangedCallback(evt =>
            {
                _searchFilter = evt.newValue ?? "";
                _targetPackageFocus = null;
                PopulatePackageList();
            });
            _searchField.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode != KeyCode.Escape || string.IsNullOrEmpty(_searchField.value)) return;
                _searchField.value = "";
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            box.Add(_searchField);

            // Manual placeholder: TextField.textEdition.placeholder only exists from Unity 2023.1.
            _searchPlaceholder = new Label("Search by name, package id, category or description…   (Ctrl+F)");
            _searchPlaceholder.AddToClassList("hub-search-placeholder");
            _searchPlaceholder.pickingMode = PickingMode.Ignore;
            _searchPlaceholder.style.position = Position.Absolute;
            _searchPlaceholder.style.left = 8;
            _searchPlaceholder.style.right = 8;
            _searchPlaceholder.style.top = 0;
            _searchPlaceholder.style.bottom = 0;
            _searchPlaceholder.style.unityTextAlign = TextAnchor.MiddleLeft;
            _searchPlaceholder.style.fontSize = 11;
            _searchPlaceholder.style.color = new StyleColor(new Color(0.58f, 0.64f, 0.72f, 0.65f));
            _searchPlaceholder.style.overflow = Overflow.Hidden;
            box.Add(_searchPlaceholder);
            row.Add(box);

            _searchClearButton = PackageHubUIStyle.CreateButton("Clear", "hub-btn-secondary", () =>
            {
                ClearFilters();
                RenderActiveTab();
                _searchField?.schedule.Execute(() => _searchField?.Focus());
            });
            _searchClearButton.tooltip = "Clear search and filters (Esc clears the text)";
            _searchClearButton.style.marginLeft = 6;
            _searchClearButton.style.paddingTop = 3;
            _searchClearButton.style.paddingBottom = 3;
            _searchClearButton.style.fontSize = 10;
            row.Add(_searchClearButton);

            _resultCountLabel = new Label();
            _resultCountLabel.AddToClassList("hub-search-count");
            _resultCountLabel.style.fontSize = 10.5f;
            _resultCountLabel.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            _resultCountLabel.style.marginLeft = 10;
            _resultCountLabel.style.minWidth = 70;
            _resultCountLabel.style.unityTextAlign = TextAnchor.MiddleRight;
            _resultCountLabel.style.flexShrink = 0;
            row.Add(_resultCountLabel);

            return row;
        }

        private VisualElement BuildFilterChipRow(bool isInstalledTab, List<PackageItem> basePackages)
        {
            var chipRow = new VisualElement();
            chipRow.AddToClassList("hub-filter-chips");
            chipRow.style.flexDirection = FlexDirection.Row;
            chipRow.style.flexWrap = Wrap.Wrap;
            chipRow.style.alignItems = Align.Center;

            chipRow.Add(CreateFilterChip($"All  {basePackages.Count}", _selectedCategory == AllCategories,
                PackageHubUIStyle.ColAccent, () => _selectedCategory = AllCategories));

            // Catalog order, only categories that have packages on this tab.
            var categories = PackageCatalog.KnownPackages.Select(k => k.Category)
                .Concat(basePackages.Select(p => p.Category))
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var cat in categories)
            {
                var count = basePackages.Count(p => string.Equals(p.Category, cat, StringComparison.OrdinalIgnoreCase));
                if (count == 0) continue;

                var category = cat;
                var isSelected = string.Equals(_selectedCategory, category, StringComparison.OrdinalIgnoreCase);
                chipRow.Add(CreateFilterChip($"{category}  {count}", isSelected, PackageHubUIStyle.ColAccent,
                    () => _selectedCategory = isSelected ? AllCategories : category));
            }

            var updates = basePackages.Count(p => p.IsInstalled && p.HasUpdate);
            if (isInstalledTab && updates > 0)
            {
                var divider = new VisualElement();
                divider.style.width = 1;
                divider.style.height = 16;
                divider.style.marginLeft = 4;
                divider.style.marginRight = 8;
                divider.style.marginBottom = 4;
                divider.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
                chipRow.Add(divider);

                chipRow.Add(CreateFilterChip($"Updates  {updates}", _onlyUpdates, PackageHubUIStyle.ColAmber,
                    () => _onlyUpdates = !_onlyUpdates));
            }

            return chipRow;
        }

        private Button CreateFilterChip(string text, bool isActive, Color activeColor, Action applyFilter)
        {
            var chip = new Button(() =>
            {
                applyFilter();
                _targetPackageFocus = null;
                RenderActiveTab();
            })
            {
                text = text
            };
            chip.AddToClassList("hub-filter-chip");
            chip.style.paddingTop = 3;
            chip.style.paddingBottom = 3;
            chip.style.paddingLeft = 9;
            chip.style.paddingRight = 9;
            chip.style.SetRadius(10);
            chip.style.borderTopWidth = 1;
            chip.style.borderBottomWidth = 1;
            chip.style.borderLeftWidth = 1;
            chip.style.borderRightWidth = 1;
            chip.style.fontSize = 10.5f;
            chip.style.marginLeft = 0;
            chip.style.marginRight = 6;
            chip.style.marginBottom = 4;
            chip.style.flexShrink = 0;

            var borderColor = isActive ? activeColor : new Color(0.22f, 0.26f, 0.34f);
            chip.style.borderTopColor = new StyleColor(borderColor);
            chip.style.borderBottomColor = new StyleColor(borderColor);
            chip.style.borderLeftColor = new StyleColor(borderColor);
            chip.style.borderRightColor = new StyleColor(borderColor);

            if (isActive)
            {
                chip.AddToClassList("hub-filter-chip--active");
                chip.style.backgroundColor = new StyleColor(activeColor);
                chip.style.color = new StyleColor(new Color(0.06f, 0.09f, 0.16f));
                chip.style.unityFontStyleAndWeight = FontStyle.Bold;
            }
            else
            {
                chip.style.backgroundColor = new StyleColor(new Color(0.14f, 0.16f, 0.22f));
                chip.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            }
            return chip;
        }

        /// <summary>Refreshes the bits of the search bar that depend on the current results, without rebuilding it.</summary>
        private void UpdateSearchChrome(int shown, int total)
        {
            if (_searchPlaceholder != null)
                _searchPlaceholder.style.display = string.IsNullOrEmpty(_searchFilter) ? DisplayStyle.Flex : DisplayStyle.None;

            if (_searchClearButton != null)
                _searchClearButton.style.display = IsFilterActive ? DisplayStyle.Flex : DisplayStyle.None;

            if (_resultCountLabel != null)
            {
                _resultCountLabel.text = IsFilterActive ? $"{shown} of {total}" : $"{total} packages";
                _resultCountLabel.style.color = new StyleColor(IsFilterActive && shown == 0
                    ? PackageHubUIStyle.ColAmber
                    : PackageHubUIStyle.ColTextMuted);
            }
        }

        private void FocusSearchField()
        {
            if (_searchField == null || (_currentTab != Tab.Installed && _currentTab != Tab.ExploreCatalog)) return;
            _searchField.Focus();
            _searchField.SelectAll();
        }

        #endregion

        #region Package Card Builder (with Dashboard shortcuts & Actions)

        private VisualElement BuildPackageCard(PackageItem item, bool isInstalledTab, string suggestionReason = null)
        {
            var isFocused = !string.IsNullOrEmpty(_targetPackageFocus) &&
                            string.Equals(item.PackageId, _targetPackageFocus, StringComparison.OrdinalIgnoreCase);

            var card = new VisualElement();
            var isUpdating = item.IsUpdating;
            card.AddToClassList("hub-card");
            card.userData = item.PackageId;
            card.style.flexShrink = 0;
            card.style.backgroundColor = new StyleColor(isFocused ? new Color(0.13f, 0.16f, 0.24f) : PackageHubUIStyle.ColCardBg);
            card.style.borderTopWidth = 1;
            card.style.borderBottomWidth = 1;
            card.style.borderLeftWidth = isUpdating ? 4 : (isFocused ? 3 : 1);
            card.style.borderRightWidth = 1;
            card.style.borderTopColor = new StyleColor(isFocused ? PackageHubUIStyle.ColAccent : PackageHubUIStyle.ColCardBorder);
            card.style.borderBottomColor = new StyleColor(isFocused ? PackageHubUIStyle.ColAccent : PackageHubUIStyle.ColCardBorder);
            card.style.borderLeftColor = new StyleColor(isUpdating ? PackageHubUIStyle.ColAmber : (isFocused ? PackageHubUIStyle.ColAccent : PackageHubUIStyle.ColCardBorder));
            card.style.borderRightColor = new StyleColor(isFocused ? PackageHubUIStyle.ColAccent : PackageHubUIStyle.ColCardBorder);
            card.style.SetRadius(8);
            card.style.paddingTop = 12;
            card.style.paddingBottom = 12;
            card.style.paddingLeft = 14;
            card.style.paddingRight = 14;
            card.style.marginBottom = 10;

            // Top Header: Name, Category, Badges
            var header = new VisualElement();
            header.AddToClassList("hub-card-header");
            header.style.flexDirection = FlexDirection.Row;
            header.style.flexWrap = Wrap.Wrap;
            header.style.alignItems = Align.FlexStart;
            header.style.justifyContent = Justify.SpaceBetween;
            header.style.marginBottom = 6;

            var identity = new VisualElement();
            identity.AddToClassList("hub-card-identity");
            identity.style.flexDirection = FlexDirection.Row;
            identity.style.flexWrap = Wrap.Wrap;
            identity.style.alignItems = Align.Center;
            identity.style.flexGrow = 1;
            identity.style.flexShrink = 1;
            identity.style.minWidth = 180;
            identity.style.marginRight = 8;
            identity.style.marginBottom = 4;

            var titleLbl = new Label(item.DisplayName);
            titleLbl.AddToClassList("hub-card-title");
            titleLbl.style.fontSize = 14;
            titleLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            titleLbl.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            titleLbl.style.flexShrink = 0;
            titleLbl.style.marginRight = 8;
            titleLbl.style.marginBottom = 2;
            identity.Add(titleLbl);

            var catBadge = new Label(item.Category);
            catBadge.AddToClassList("hub-card-category");
            catBadge.style.backgroundColor = new StyleColor(new Color(0.14f, 0.16f, 0.22f));
            catBadge.style.borderTopWidth = 1;
            catBadge.style.borderBottomWidth = 1;
            catBadge.style.borderLeftWidth = 1;
            catBadge.style.borderRightWidth = 1;
            catBadge.style.borderTopColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
            catBadge.style.borderBottomColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
            catBadge.style.borderLeftColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
            catBadge.style.borderRightColor = new StyleColor(new Color(0.22f, 0.26f, 0.34f));
            catBadge.style.SetRadius(4);
            catBadge.style.paddingTop = 2;
            catBadge.style.paddingBottom = 2;
            catBadge.style.paddingLeft = 7;
            catBadge.style.paddingRight = 7;
            catBadge.style.fontSize = 10;
            catBadge.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            catBadge.style.marginLeft = 0;
            catBadge.style.marginRight = 6;
            catBadge.style.marginBottom = 2;
            catBadge.style.flexShrink = 0;
            identity.Add(catBadge);

            header.Add(identity);

            // Badges row
            var badgesRow = new VisualElement();
            badgesRow.AddToClassList("hub-card-badges");
            badgesRow.style.flexDirection = FlexDirection.Row;
            badgesRow.style.flexWrap = Wrap.Wrap;
            badgesRow.style.alignItems = Align.Center;
            badgesRow.style.alignSelf = Align.FlexStart;
            badgesRow.style.flexShrink = 0;
            badgesRow.style.marginBottom = 4;

            if (item.IsUpdating)
            {
                var spinner = SpinnerFrames[_spinnerIndex % SpinnerFrames.Length];
                badgesRow.Add(PackageHubUIStyle.CreateBadge($"{spinner} INSTALLING...", "hub-badge-busy hub-badge-update"));
            }
            else if (item.IsChecking)
            {
                badgesRow.Add(PackageHubUIStyle.CreateBadge("Checking...", "hub-badge-neutral"));
            }
            else if (item.IsInstalled)
            {
                if (item.HasUpdate)
                {
                    badgesRow.Add(PackageHubUIStyle.CreateBadge($"UPDATE: v{item.InstalledVersion} ➔ v{item.LatestRemoteVersion}", "hub-badge-update"));
                }
                else
                {
                    badgesRow.Add(PackageHubUIStyle.CreateBadge($"v{item.InstalledVersion} (Latest)", "hub-badge-pass"));
                }
            }
            else
            {
                badgesRow.Add(PackageHubUIStyle.CreateBadge("Available", "hub-badge-neutral"));
            }

            var relTime = item.GetRelativeReleaseTime();
            if (!string.IsNullOrEmpty(relTime))
            {
                var timeBadge = PackageHubUIStyle.CreateBadge($"🕒 {relTime}", "hub-badge-time");
                timeBadge.style.marginLeft = 0;
                timeBadge.style.marginRight = 6;
                timeBadge.style.marginBottom = 2;
                timeBadge.style.flexShrink = 0;
                badgesRow.Add(timeBadge);
            }

            header.Add(badgesRow);
            card.Add(header);

            // Description
            var desc = new Label(item.Description);
            desc.AddToClassList("hub-card-desc");
            desc.style.fontSize = 11.5f;
            desc.style.color = new StyleColor(new Color(0.80f, 0.84f, 0.89f));
            desc.style.marginTop = 2;
            desc.style.marginBottom = 8;
            desc.style.whiteSpace = WhiteSpace.Normal;
            card.Add(desc);

            if (!string.IsNullOrEmpty(suggestionReason))
            {
                var why = PackageHubUIStyle.CreateIconLabel($"💡 {suggestionReason}");
                why.AddToClassList("hub-card-suggestion");
                why.style.fontSize = 10.5f;
                why.style.unityFontStyleAndWeight = FontStyle.Bold;
                why.style.color = new StyleColor(PackageHubUIStyle.ColAmber);
                why.style.marginBottom = 8;
                card.Add(why);
            }

            // Meta Row with Dashboard shortcuts, actions, and Package ID
            var metaRow = new VisualElement();
            metaRow.AddToClassList("hub-card-meta-row");
            metaRow.style.flexDirection = FlexDirection.Row;
            metaRow.style.flexWrap = Wrap.Wrap;
            metaRow.style.alignItems = Align.Center;
            metaRow.style.justifyContent = Justify.SpaceBetween;
            metaRow.style.borderTopWidth = 1;
            metaRow.style.borderTopColor = new StyleColor(new Color(1f, 1f, 1f, 0.06f));
            metaRow.style.paddingTop = 8;
            metaRow.style.marginTop = 4;

            var leftMeta = new VisualElement();
            leftMeta.AddToClassList("hub-card-left-meta");
            leftMeta.style.flexDirection = FlexDirection.Column;
            leftMeta.style.flexGrow = 1;
            leftMeta.style.flexShrink = 1;
            leftMeta.style.minWidth = 180;
            leftMeta.style.marginRight = 8;
            leftMeta.style.marginBottom = 4;

            var idLabel = new Label(item.PackageId);
            idLabel.AddToClassList("hub-card-id");
            idLabel.style.fontSize = 10.5f;
            idLabel.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            idLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            idLabel.style.flexShrink = 0;
            idLabel.style.marginBottom = 2;
            leftMeta.Add(idLabel);

            // DASHBOARD SHORTCUTS FOR INSTALLED PACKAGE
            var dashInfo = PackageDashboardLauncher.GetDashboardInfo(item.PackageId);
            if (item.IsInstalled && dashInfo != null)
            {
                var shortcutsRow = new VisualElement();
                shortcutsRow.AddToClassList("hub-shortcuts-row");
                shortcutsRow.style.flexDirection = FlexDirection.Row;
                shortcutsRow.style.alignItems = Align.Center;
                shortcutsRow.style.flexWrap = Wrap.Wrap;
                shortcutsRow.style.marginTop = 6;

                // Primary Dashboard Button
                if (dashInfo.PrimaryDashboard != null)
                {
                    var dashBtn = PackageHubUIStyle.CreateButton(
                        $"⚡ Open {dashInfo.PrimaryTitle}",
                        "hub-btn-dashboard",
                        () =>
                        {
                            PackageDashboardLauncher.Launch(dashInfo.PrimaryDashboard, item.RepoUrl);
                        }
                    );
                    dashBtn.style.paddingTop = 4;
                    dashBtn.style.paddingBottom = 4;
                    dashBtn.style.paddingLeft = 10;
                    dashBtn.style.paddingRight = 10;
                    dashBtn.style.fontSize = 11;
                    dashBtn.style.marginLeft = 0;
                    dashBtn.style.marginRight = 6;
                    dashBtn.style.marginBottom = 4;
                    dashBtn.style.flexShrink = 0;
                    dashBtn.tooltip = $"Launch {dashInfo.PrimaryTitle} ({dashInfo.PrimaryDashboard.MenuItemPath})";
                    shortcutsRow.Add(dashBtn);
                }

                // Secondary tool buttons
                foreach (var sec in dashInfo.SecondaryTools)
                {
                    var secBtn = PackageHubUIStyle.CreateButton(
                        $"{sec.Icon} {sec.Title}",
                        "hub-btn-secondary",
                        () =>
                        {
                            PackageDashboardLauncher.Launch(sec, item.RepoUrl);
                        }
                    );
                    secBtn.style.paddingTop = 3;
                    secBtn.style.paddingBottom = 3;
                    secBtn.style.paddingLeft = 8;
                    secBtn.style.paddingRight = 8;
                    secBtn.style.fontSize = 10;
                    secBtn.style.marginLeft = 0;
                    secBtn.style.marginRight = 4;
                    secBtn.style.marginBottom = 4;
                    secBtn.style.flexShrink = 0;
                    secBtn.tooltip = $"Open {sec.Title} ({sec.MenuItemPath})";
                    shortcutsRow.Add(secBtn);
                }

                leftMeta.Add(shortcutsRow);
            }

            metaRow.Add(leftMeta);

            // Right Actions: Install / Update, Changelog, GitHub
            var actions = new VisualElement();
            actions.AddToClassList("hub-card-actions");
            actions.style.flexDirection = FlexDirection.Row;
            actions.style.flexWrap = Wrap.Wrap;
            actions.style.alignItems = Align.Center;
            actions.style.flexShrink = 0;
            actions.style.marginTop = 2;
            actions.style.marginBottom = 4;

            if (item.IsUpdating)
            {
                var spinner = SpinnerFrames[_spinnerIndex % SpinnerFrames.Length];
                var busyBtn = PackageHubUIStyle.CreateButton(
                    $"{spinner} Installing...",
                    "hub-btn-warning hub-btn-busy",
                    null
                );
                busyBtn.SetEnabled(false);
                busyBtn.style.marginLeft = 0;
                busyBtn.style.marginRight = 6;
                busyBtn.style.marginBottom = 4;
                busyBtn.style.flexShrink = 0;
                actions.Add(busyBtn);
            }
            else if (item.IsInstalled)
            {
                if (item.HasUpdate)
                {
                    var isBusy = PackageInstaller.IsBusy;
                    var updateBtn = PackageHubUIStyle.CreateButton(
                        $"⚡ Update to v{item.LatestRemoteVersion}",
                        "hub-btn-warning",
                        () =>
                        {
                            PackageInstaller.InstallOrUpdate(item, item.LatestRemoteVersion, (success, err) =>
                            {
                                RefreshPackages(false);
                                RebuildHeader();
                                RebuildMetrics();
                                RenderActiveTab();
                            });
                            RebuildHeader();
                            RenderActiveTab();
                        }
                    );
                    updateBtn.SetEnabled(!isBusy);
                    if (isBusy)
                    {
                        updateBtn.tooltip = "Another package installation is currently in progress...";
                    }
                    updateBtn.style.marginLeft = 0;
                    updateBtn.style.marginRight = 6;
                    updateBtn.style.marginBottom = 4;
                    updateBtn.style.flexShrink = 0;
                    actions.Add(updateBtn);
                }
            }
            else
            {
                var isBusy = PackageInstaller.IsBusy;
                var installBtn = PackageHubUIStyle.CreateButton(
                    "Install to Project",
                    "hub-btn-primary",
                    () =>
                    {
                        PackageInstaller.InstallOrUpdate(item, null, (success, err) =>
                        {
                            RefreshPackages(false);
                            RebuildHeader();
                            RebuildMetrics();
                            RenderActiveTab();
                        });
                        RebuildHeader();
                        RenderActiveTab();
                    }
                );
                installBtn.SetEnabled(!isBusy);
                if (isBusy)
                {
                    installBtn.tooltip = "Another package installation is currently in progress...";
                }
                installBtn.style.marginLeft = 0;
                installBtn.style.marginRight = 6;
                installBtn.style.marginBottom = 4;
                installBtn.style.flexShrink = 0;
                actions.Add(installBtn);
            }

            // Release Notes Toggle
            if (!string.IsNullOrEmpty(item.ReleaseNotes))
            {
                var notesBtn = PackageHubUIStyle.CreateButton(
                    item.ExpandedNotes ? "▼ Notes" : "▶ Notes",
                    "hub-btn-secondary",
                    () =>
                    {
                        item.ExpandedNotes = !item.ExpandedNotes;
                        RenderActiveTab();
                    }
                );
                notesBtn.style.marginLeft = 0;
                notesBtn.style.marginRight = 6;
                notesBtn.style.marginBottom = 4;
                notesBtn.style.flexShrink = 0;
                actions.Add(notesBtn);
            }

            // GitHub Button
            var ghBtn = PackageHubUIStyle.CreateButton(
                "GitHub ↗",
                "hub-btn-secondary",
                () =>
                {
                    Application.OpenURL(item.RepoUrl);
                }
            );
            ghBtn.style.marginLeft = 0;
            ghBtn.style.marginRight = 0;
            ghBtn.style.marginBottom = 4;
            ghBtn.style.flexShrink = 0;
            actions.Add(ghBtn);

            metaRow.Add(actions);
            card.Add(metaRow);

            // Inline Release Notes Container
            if (item.ExpandedNotes && !string.IsNullOrEmpty(item.ReleaseNotes))
            {
                var notesContainer = new VisualElement();
                notesContainer.AddToClassList("hub-notes-container");
                notesContainer.style.backgroundColor = new StyleColor(new Color(0.08f, 0.09f, 0.12f));
                notesContainer.style.SetRadius(6);
                notesContainer.style.paddingTop = 10;
                notesContainer.style.paddingBottom = 10;
                notesContainer.style.paddingLeft = 12;
                notesContainer.style.paddingRight = 12;
                notesContainer.style.marginTop = 8;
                notesContainer.style.flexShrink = 0;

                var notesHeader = new Label($"Release Notes for v{item.LatestRemoteVersion ?? item.InstalledVersion}");
                notesHeader.style.fontSize = 11;
                notesHeader.style.unityFontStyleAndWeight = FontStyle.Bold;
                notesHeader.style.color = new StyleColor(PackageHubUIStyle.ColAccent);
                notesHeader.style.marginBottom = 6;
                notesContainer.Add(notesHeader);

                var notesText = new Label(FormatReleaseNotes(item.ReleaseNotes));
                notesText.style.fontSize = 11;
                notesText.style.color = new StyleColor(new Color(0.80f, 0.84f, 0.89f));
                notesText.style.whiteSpace = WhiteSpace.Normal;
                notesContainer.Add(notesText);

                card.Add(notesContainer);
            }

            return card;
        }

        private string FormatReleaseNotes(string markdown)
        {
            if (string.IsNullOrEmpty(markdown)) return "";

            var lines = markdown.Split('\n');
            var result = new System.Text.StringBuilder();

            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd('\r');
                var trimmed = line.Trim();

                if (trimmed.StartsWith("### Added") || trimmed.StartsWith("#### Added"))
                    result.AppendLine("✦ Added:");
                else if (trimmed.StartsWith("### Fixed") || trimmed.StartsWith("#### Fixed"))
                    result.AppendLine("✔ Fixed:");
                else if (trimmed.StartsWith("### Changed") || trimmed.StartsWith("#### Changed"))
                    result.AppendLine("⚡ Changed:");
                else if (trimmed.StartsWith("###") || trimmed.StartsWith("##"))
                    result.AppendLine($"• {trimmed.TrimStart('#').Trim()}");
                else if (trimmed.StartsWith("- ") || trimmed.StartsWith("* "))
                    result.AppendLine($"  - {trimmed.Substring(2)}");
                else if (!string.IsNullOrWhiteSpace(line))
                    result.AppendLine(line);
                else
                    result.AppendLine();
            }

            return result.ToString().Trim();
        }

        #endregion

        #region Tab 2: About Cezar Wagenheimer & Ecosystem

        private VisualElement BuildAboutView()
        {
            var scroll = new ScrollView();
            scroll.style.flexGrow = 1;

            // 1. Hero Bio Card
            var hero = new VisualElement();
            hero.AddToClassList("hub-about-hero");
            hero.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            hero.style.borderTopWidth = 1;
            hero.style.borderRightWidth = 1;
            hero.style.borderBottomWidth = 1;
            hero.style.borderLeftWidth = 4;
            hero.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            hero.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            hero.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            hero.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColAccent);
            hero.style.SetRadius(8);
            hero.style.paddingTop = 18;
            hero.style.paddingBottom = 18;
            hero.style.paddingLeft = 18;
            hero.style.paddingRight = 18;
            hero.style.marginBottom = 12;

            var heroTitle = new Label("Cezar Wagenheimer");
            heroTitle.style.fontSize = 20;
            heroTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            heroTitle.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            hero.Add(heroTitle);

            var heroSubtitle = new Label("Lead Game Developer • Tools & Engine Systems Architect • Open-Source Maintainer");
            heroSubtitle.style.fontSize = 12;
            heroSubtitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            heroSubtitle.style.color = new StyleColor(PackageHubUIStyle.ColAccent);
            heroSubtitle.style.marginTop = 2;
            heroSubtitle.style.marginBottom = 8;
            hero.Add(heroSubtitle);

            var bioText = new Label(
                "Passionate game software engineer with extensive experience developing commercial cross-platform titles, " +
                "designing high-throughput CI/CD build automation, and engineering zero-friction Unity packages. " +
                "The Wagenheimer Unity Suite powers production-grade commercial games with clean code, robust architectural patterns, " +
                "and modern UI Toolkit developer workflows."
            );
            bioText.style.fontSize = 12;
            bioText.style.color = new StyleColor(new Color(0.80f, 0.84f, 0.89f));
            bioText.style.whiteSpace = WhiteSpace.Normal;
            bioText.style.marginBottom = 12;
            hero.Add(bioText);

            // Social & Contact links
            var socials = new VisualElement();
            socials.AddToClassList("hub-hero-socials");
            socials.style.flexDirection = FlexDirection.Row;
            socials.style.alignItems = Align.Center;
            socials.style.flexWrap = Wrap.Wrap;

            var b1 = PackageHubUIStyle.CreateButton("🌐 Official Website (wagenheimer.com)", "hub-btn-primary", () =>
            {
                Application.OpenURL("https://wagenheimer.com");
            });
            b1.style.marginRight = 6;
            b1.style.marginBottom = 6;
            socials.Add(b1);

            var b2 = PackageHubUIStyle.CreateButton("🐙 GitHub (@wagenheimer)", "hub-btn-secondary", () =>
            {
                Application.OpenURL("https://github.com/wagenheimer");
            });
            b2.style.marginRight = 6;
            b2.style.marginBottom = 6;
            socials.Add(b2);

            var b3 = PackageHubUIStyle.CreateButton("💼 LinkedIn Profile", "hub-btn-secondary", () =>
            {
                Application.OpenURL("https://www.linkedin.com/in/cezar-wagenheimer/");
            });
            b3.style.marginRight = 6;
            b3.style.marginBottom = 6;
            socials.Add(b3);

            var b4 = PackageHubUIStyle.CreateButton("✉️ Contact & Support", "hub-btn-secondary", () =>
            {
                Application.OpenURL("mailto:cezar@wagenheimer.com");
            });
            b4.style.marginBottom = 6;
            socials.Add(b4);

            hero.Add(socials);
            scroll.Add(hero);

            // 2. Architectural Principles Card
            var principlesHeader = new Label("Engineering Philosophy & Principles");
            principlesHeader.style.fontSize = 13;
            principlesHeader.style.unityFontStyleAndWeight = FontStyle.Bold;
            principlesHeader.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            principlesHeader.style.marginBottom = 8;
            principlesHeader.style.marginTop = 6;
            scroll.Add(principlesHeader);

            scroll.Add(BuildPrincipleItem(
                "⚡ Zero-Boilerplate & Frictionless Setup",
                "Every package in the suite is designed to initialize and configure itself out of the box with intelligent defaults. No tedious XML/JSON editing or fragile boilerplate code."
            ));

            scroll.Add(BuildPrincipleItem(
                "🛡️ Commercial Battle-Tested",
                "Proven in live-ops commercial titles with millions of downloads across Steam, Google Play, Apple App Store, and macOS. Engineered to handle memory constraints and multi-platform nuances."
            ));

            scroll.Add(BuildPrincipleItem(
                "🧩 Decoupled & Modular Architecture",
                "Zero forced monolithic dependencies. Each package fulfills one responsibility with precision. Use only what your game requires, whether it is CloudSave, RateControl, or BuildPipeline."
            ));

            scroll.Add(BuildPrincipleItem(
                "🔄 Continuous Automation & SemVer",
                "Enforces Conventional Commits (feat, fix, refactor), automated CHANGELOG extraction, GitHub-backed UPM delivery, and non-intrusive background update discovery."
            ));

            // 3. Full Ecosystem Directory Grid
            var ecoHeader = new Label("The Wagenheimer Unity Ecosystem");
            ecoHeader.style.fontSize = 13;
            ecoHeader.style.unityFontStyleAndWeight = FontStyle.Bold;
            ecoHeader.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            ecoHeader.style.marginBottom = 8;
            ecoHeader.style.marginTop = 12;
            scroll.Add(ecoHeader);

            var grid = new VisualElement();
            grid.AddToClassList("hub-ecosystem-grid");
            grid.style.flexDirection = FlexDirection.Row;
            grid.style.flexWrap = Wrap.Wrap;
            grid.style.justifyContent = Justify.SpaceBetween;

            foreach (var pkg in PackageCatalog.KnownPackages)
            {
                var isInst = _allPackages.Any(p => p.IsInstalled && string.Equals(p.PackageId, pkg.PackageId, StringComparison.OrdinalIgnoreCase));
                var cell = new VisualElement();
                cell.AddToClassList("hub-ecosystem-cell");
                cell.style.width = Length.Percent(49);
                cell.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
                cell.style.borderTopWidth = 1;
                cell.style.borderBottomWidth = 1;
                cell.style.borderLeftWidth = 1;
                cell.style.borderRightWidth = 1;
                cell.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
                cell.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
                cell.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
                cell.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
                cell.style.SetRadius(6);
                cell.style.paddingTop = 10;
                cell.style.paddingBottom = 10;
                cell.style.paddingLeft = 10;
                cell.style.paddingRight = 10;
                cell.style.marginBottom = 8;

                var topCell = new VisualElement();
                topCell.style.flexDirection = FlexDirection.Row;
                topCell.style.justifyContent = Justify.SpaceBetween;
                topCell.style.alignItems = Align.Center;

                var nameLbl = new Label(pkg.DisplayName);
                nameLbl.style.fontSize = 12;
                nameLbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                nameLbl.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
                topCell.Add(nameLbl);

                var stBadge = PackageHubUIStyle.CreateBadge(
                    isInst ? "INSTALLED" : "AVAILABLE",
                    isInst ? "hub-badge-pass" : "hub-badge-neutral"
                );
                topCell.Add(stBadge);
                cell.Add(topCell);

                var dLbl = new Label(pkg.Description);
                dLbl.style.fontSize = 10.5f;
                dLbl.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
                dLbl.style.marginTop = 4;
                dLbl.style.whiteSpace = WhiteSpace.Normal;
                cell.Add(dLbl);

                var cellFooter = new VisualElement();
                cellFooter.style.flexDirection = FlexDirection.Row;
                cellFooter.style.justifyContent = Justify.SpaceBetween;
                cellFooter.style.alignItems = Align.Center;
                cellFooter.style.marginTop = 6;

                var catLbl = new Label(pkg.Category);
                catLbl.style.fontSize = 9.5f;
                catLbl.style.color = new StyleColor(PackageHubUIStyle.ColAccent);
                cellFooter.Add(catLbl);

                var ghLink = new Label("Repo ↗");
                ghLink.style.fontSize = 10;
                ghLink.style.color = new StyleColor(new Color(0.5f, 0.7f, 1f));
                ghLink.RegisterCallback<ClickEvent>(_ => Application.OpenURL(pkg.RepoUrl));
                cellFooter.Add(ghLink);

                cell.Add(cellFooter);
                grid.Add(cell);
            }

            scroll.Add(grid);
            return scroll;
        }

        private VisualElement BuildPrincipleItem(string title, string description)
        {
            var card = new VisualElement();
            card.AddToClassList("hub-principle-card");
            card.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            card.style.borderTopWidth = 1;
            card.style.borderBottomWidth = 1;
            card.style.borderLeftWidth = 1;
            card.style.borderRightWidth = 1;
            card.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            card.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            card.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            card.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            card.style.SetRadius(6);
            card.style.paddingTop = 10;
            card.style.paddingBottom = 10;
            card.style.paddingLeft = 12;
            card.style.paddingRight = 12;
            card.style.marginBottom = 8;

            var t = new Label(title);
            t.style.fontSize = 12;
            t.style.unityFontStyleAndWeight = FontStyle.Bold;
            t.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            t.style.marginBottom = 3;
            card.Add(t);

            var d = new Label(description);
            d.style.fontSize = 11;
            d.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            d.style.whiteSpace = WhiteSpace.Normal;
            card.Add(d);

            return card;
        }

        #endregion

        #region Tab 3: Settings & Maintenance View

        private VisualElement BuildSettingsView()
        {
            var scroll = new ScrollView();
            scroll.style.flexGrow = 1;

            // Auto-check settings card
            var autoCard = new VisualElement();
            autoCard.AddToClassList("hub-card");
            autoCard.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            autoCard.style.SetRadius(8);
            autoCard.style.paddingTop = 12;
            autoCard.style.paddingBottom = 12;
            autoCard.style.paddingLeft = 14;
            autoCard.style.paddingRight = 14;
            autoCard.style.marginBottom = 10;

            var autoTitle = new Label("Automated Background Checks");
            autoTitle.style.fontSize = 13;
            autoTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            autoTitle.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            autoCard.Add(autoTitle);

            var autoCheck = EditorPrefs.GetBool(PackageHubAutoChecker.PrefAutoCheck, true);
            var checkToggle = new Toggle("Check for Package Updates on Editor Startup (runs once daily in background)")
            {
                value = autoCheck
            };
            checkToggle.RegisterValueChangedCallback(evt =>
            {
                EditorPrefs.SetBool(PackageHubAutoChecker.PrefAutoCheck, evt.newValue);
            });
            checkToggle.style.marginTop = 8;
            autoCard.Add(checkToggle);

            var autoOpen = EditorPrefs.GetBool(PackageHubAutoChecker.PrefAutoOpenWindow, false);
            var openToggle = new Toggle("Automatically open Hub window when new package updates are discovered")
            {
                value = autoOpen
            };
            openToggle.RegisterValueChangedCallback(evt =>
            {
                EditorPrefs.SetBool(PackageHubAutoChecker.PrefAutoOpenWindow, evt.newValue);
            });
            openToggle.style.marginTop = 6;
            autoCard.Add(openToggle);

            scroll.Add(autoCard);

            // Cache & Maintenance card
            var cacheCard = new VisualElement();
            cacheCard.AddToClassList("hub-card");
            cacheCard.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            cacheCard.style.SetRadius(8);
            cacheCard.style.paddingTop = 12;
            cacheCard.style.paddingBottom = 12;
            cacheCard.style.paddingLeft = 14;
            cacheCard.style.paddingRight = 14;
            cacheCard.style.marginBottom = 10;

            var cacheTitle = new Label("Cache & Package Operations");
            cacheTitle.style.fontSize = 13;
            cacheTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            cacheTitle.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            cacheCard.Add(cacheTitle);

            var cacheActions = new VisualElement();
            cacheActions.style.flexDirection = FlexDirection.Row;
            cacheActions.style.marginTop = 8;

            var btnRescan = PackageHubUIStyle.CreateButton("Force Re-scan Packages", "hub-btn-secondary", () =>
            {
                RefreshPackages(true);
                RebuildHeader();
                RebuildMetrics();
                RenderActiveTab();
            });
            btnRescan.style.marginRight = 6;
            cacheActions.Add(btnRescan);

            var btnClearTs = PackageHubUIStyle.CreateButton("Clear Check Schedule Timestamp", "hub-btn-secondary", () =>
            {
                EditorPrefs.DeleteKey(PackageHubAutoChecker.PrefLastCheck);
                Debug.Log("[Wagenheimer Package Hub] Reset check schedule. Next startup will check automatically.");
            });
            btnClearTs.style.marginRight = 6;
            cacheActions.Add(btnClearTs);

            var btnUpm = PackageHubUIStyle.CreateButton("Open Unity Package Manager", "hub-btn-secondary", () =>
            {
                UnityEditor.PackageManager.UI.Window.Open("");
            });
            cacheActions.Add(btnUpm);

            cacheCard.Add(cacheActions);
            scroll.Add(cacheCard);

            // Google Dependencies & EDM4U Maintenance Card
            var googleCard = new VisualElement();
            googleCard.AddToClassList("hub-card");
            googleCard.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            googleCard.style.SetRadius(8);
            googleCard.style.paddingTop = 12;
            googleCard.style.paddingBottom = 12;
            googleCard.style.paddingLeft = 14;
            googleCard.style.paddingRight = 14;
            googleCard.style.marginBottom = 10;

            var googleTitle = new Label("Google In-App Review & EDM4U Dependencies");
            googleTitle.style.fontSize = 13;
            googleTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            googleTitle.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            googleCard.Add(googleTitle);

            var googleSub = new Label("Official dependencies required for Android In-App Review with RateControl. Recommended setup uses verified Git URLs with zero Scoped Registries.");
            googleSub.style.fontSize = 11;
            googleSub.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            googleSub.style.marginTop = 3;
            googleCard.Add(googleSub);

            var gDiag = GoogleDependencyManager.Detect();
            var statusRow = new VisualElement();
            statusRow.style.flexDirection = FlexDirection.Row;
            statusRow.style.alignItems = Align.Center;
            statusRow.style.marginTop = 8;

            var statusBadge = PackageHubUIStyle.CreateBadge(
                gDiag.IsFullyCompliant ? "COMPLIANT (CLEAN GIT)" : (gDiag.NeedsMigration ? "ACTION REQUIRED" : "ACTIVE"),
                gDiag.IsFullyCompliant ? "hub-badge-pass" : (gDiag.NeedsMigration ? "hub-badge-warning" : "hub-badge-info")
            );
            statusRow.Add(statusBadge);

            var statusDesc = new Label(gDiag.Summary);
            statusDesc.style.fontSize = 11;
            statusDesc.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            statusDesc.style.marginLeft = 8;
            statusRow.Add(statusDesc);
            googleCard.Add(statusRow);

            var googleActions = new VisualElement();
            googleActions.style.flexDirection = FlexDirection.Row;
            googleActions.style.marginTop = 10;

            if (gDiag.NeedsMigration)
            {
                var btnMigrate = PackageHubUIStyle.CreateButton("⚡ Migrate to Recommended Git Setup", "hub-btn-warning", () =>
                {
                    if (EditorUtility.DisplayDialog("Migrate Google Dependencies",
                        "This will configure EDM4U, Play Common, Play Core, and Play Review directly via official Git repositories and remove Scoped Registries that cause Unity 'unverified package' warnings.\n\nProceed?",
                        "Migrate Now", "Cancel"))
                    {
                        GoogleDependencyManager.MigrateToRecommended(true, (success, msg) =>
                        {
                            EditorUtility.DisplayDialog("Migration Result", msg, "OK");
                            RefreshPackages(true);
                            RebuildHeader();
                            RebuildMetrics();
                            RenderActiveTab();
                        });
                    }
                });
                btnMigrate.style.marginRight = 6;
                googleActions.Add(btnMigrate);
            }

            var btnForceUpdate = PackageHubUIStyle.CreateButton("Force Refresh Git Commits", "hub-btn-secondary", () =>
            {
                if (EditorUtility.DisplayDialog("Update Google Packages",
                    "This will clear cached commit hashes for EDM4U and Google Play Review in packages-lock.json and prompt Unity to fetch the latest commits from GitHub.\n\nProceed?",
                    "Update Now", "Cancel"))
                {
                    GoogleDependencyManager.ForceUpdateGooglePackages((success, msg) =>
                    {
                        EditorUtility.DisplayDialog("Update Status", msg, "OK");
                        RefreshPackages(true);
                        RebuildHeader();
                        RebuildMetrics();
                        RenderActiveTab();
                    });
                }
            });
            btnForceUpdate.style.marginRight = 6;
            googleActions.Add(btnForceUpdate);

            googleCard.Add(googleActions);
            scroll.Add(googleCard);

            // Package Information
            var infoCard = new VisualElement();
            infoCard.AddToClassList("hub-card");
            infoCard.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            infoCard.style.SetRadius(8);
            infoCard.style.paddingTop = 12;
            infoCard.style.paddingBottom = 12;
            infoCard.style.paddingLeft = 14;
            infoCard.style.paddingRight = 14;

            var infoTitle = new Label("Package Hub Architecture");
            infoTitle.style.fontSize = 13;
            infoTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            infoTitle.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            infoCard.Add(infoTitle);

            AddInfoRow(infoCard, "Package Name", "com.wagenheimer.packagehub");
            AddInfoRow(infoCard, "Installed Version", _hubVersion);
            AddInfoRow(infoCard, "Author", "Cezar Wagenheimer");
            AddInfoRow(infoCard, "License", "MIT");
            AddInfoRow(infoCard, "GitHub Repository", "https://github.com/wagenheimer/UnityPackageHub");

            scroll.Add(infoCard);

            return scroll;
        }

        private static void AddInfoRow(VisualElement container, string label, string value)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.justifyContent = Justify.SpaceBetween;
            row.style.paddingTop = 4;
            row.style.paddingBottom = 4;

            var labelElem = new Label(label);
            labelElem.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            labelElem.style.fontSize = 11;

            var valElem = new Label(value);
            valElem.style.fontSize = 11;
            valElem.style.unityFontStyleAndWeight = FontStyle.Bold;
            valElem.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);

            row.Add(labelElem);
            row.Add(valElem);
            container.Add(row);
        }

        #endregion

        #region Footer Component

        private VisualElement BuildFooter()
        {
            var footer = new VisualElement();
            footer.AddToClassList("hub-footer");
            footer.style.flexDirection = FlexDirection.Row;
            footer.style.flexWrap = Wrap.Wrap;
            footer.style.alignItems = Align.Center;
            footer.style.justifyContent = Justify.SpaceBetween;
            footer.style.backgroundColor = new StyleColor(PackageHubUIStyle.ColCardBg);
            footer.style.borderTopWidth = 1;
            footer.style.borderBottomWidth = 1;
            footer.style.borderLeftWidth = 1;
            footer.style.borderRightWidth = 1;
            footer.style.borderTopColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            footer.style.borderBottomColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            footer.style.borderLeftColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            footer.style.borderRightColor = new StyleColor(PackageHubUIStyle.ColCardBorder);
            footer.style.SetRadius(8);
            footer.style.paddingTop = 7;
            footer.style.paddingBottom = 7;
            footer.style.paddingLeft = 14;
            footer.style.paddingRight = 14;
            footer.style.marginTop = 10;
            footer.style.flexShrink = 0;

            var leftContainer = new VisualElement();
            leftContainer.style.flexDirection = FlexDirection.Row;
            leftContainer.style.alignItems = Align.Center;
            leftContainer.style.flexWrap = Wrap.Wrap;
            leftContainer.style.flexShrink = 1;
            leftContainer.style.marginRight = 12;
            leftContainer.style.marginTop = 2;
            leftContainer.style.marginBottom = 2;

            var titleLabel = new Label($"Wagenheimer Package Hub v{_hubVersion}");
            titleLabel.style.fontSize = 11f;
            titleLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            titleLabel.style.color = new StyleColor(PackageHubUIStyle.ColTextWhite);
            titleLabel.style.flexShrink = 0;
            leftContainer.Add(titleLabel);

            var sep = new Label(" • ");
            sep.style.fontSize = 11f;
            sep.style.color = new StyleColor(new Color(0.35f, 0.40f, 0.50f));
            sep.style.flexShrink = 0;
            leftContainer.Add(sep);

            var techLabel = new Label("Built with Unity UI Toolkit");
            techLabel.style.fontSize = 11f;
            techLabel.style.color = new StyleColor(PackageHubUIStyle.ColTextMuted);
            techLabel.style.flexShrink = 0;
            leftContainer.Add(techLabel);

            footer.Add(leftContainer);

            var links = new VisualElement();
            links.AddToClassList("hub-footer-links");
            links.style.flexDirection = FlexDirection.Row;
            links.style.flexWrap = Wrap.Wrap;
            links.style.alignItems = Align.Center;
            links.style.flexShrink = 0;
            links.style.marginTop = 2;
            links.style.marginBottom = 2;

            var b1 = PackageHubUIStyle.CreateButton("🌐 wagenheimer.com", "hub-footer-btn", () =>
            {
                Application.OpenURL("https://wagenheimer.com");
            });
            b1.AddToClassList("hub-footer-btn");
            b1.style.paddingTop = 3;
            b1.style.paddingBottom = 3;
            b1.style.paddingLeft = 10;
            b1.style.paddingRight = 10;
            b1.style.fontSize = 10.5f;
            b1.style.marginRight = 6;
            b1.style.marginBottom = 2;
            b1.style.flexShrink = 0;
            links.Add(b1);

            var b2 = PackageHubUIStyle.CreateButton("GitHub ↗", "hub-footer-btn", () =>
            {
                Application.OpenURL("https://github.com/wagenheimer");
            });
            b2.AddToClassList("hub-footer-btn");
            b2.style.paddingTop = 3;
            b2.style.paddingBottom = 3;
            b2.style.paddingLeft = 10;
            b2.style.paddingRight = 10;
            b2.style.fontSize = 10.5f;
            b2.style.marginRight = 6;
            b2.style.marginBottom = 2;
            b2.style.flexShrink = 0;
            links.Add(b2);

            var b3 = PackageHubUIStyle.CreateButton("Unity UPM", "hub-footer-btn", () =>
            {
                UnityEditor.PackageManager.UI.Window.Open("");
            });
            b3.AddToClassList("hub-footer-btn");
            b3.style.paddingTop = 3;
            b3.style.paddingBottom = 3;
            b3.style.paddingLeft = 10;
            b3.style.paddingRight = 10;
            b3.style.fontSize = 10.5f;
            b3.style.marginRight = 0;
            b3.style.marginBottom = 2;
            b3.style.flexShrink = 0;
            links.Add(b3);

            footer.Add(links);
            return footer;
        }

        #endregion

        #region Operations & Updates

        public void CheckAllUpdates()
        {
            _isCheckingAll = true;
            RebuildHeader();

            var toCheck = _allPackages.Where(p => p.IsInstalled).ToList();
            if (toCheck.Count == 0) toCheck = _allPackages;

            PackageUpdateService.CheckUpdates(toCheck, () =>
            {
                _isCheckingAll = false;
                RebuildHeader();
                RebuildMetrics();
                RenderActiveTab();
            });
        }

        private void UpdateAllOutdated()
        {
            var outdated = _allPackages.Where(p => p.IsInstalled && p.HasUpdate).ToList();
            if (outdated.Count == 0) return;

            PackageInstaller.UpdateAll(outdated, () =>
            {
                RefreshPackages(true);
                RebuildHeader();
                RebuildMetrics();
                RenderActiveTab();
            });
        }

        private void RefreshPackages(bool triggerRemoteCheck)
        {
            _allPackages = PackageDiscovery.GetAllPackages();
            if (triggerRemoteCheck)
            {
                CheckAllUpdates();
            }
        }

        private void LoadPackageVersion()
        {
            try
            {
                if (File.Exists(PackageJsonPath))
                {
                    var json = File.ReadAllText(PackageJsonPath);
                    var match = Regex.Match(json, "\"version\"\\s*:\\s*\"([^\"]+)\"");
                    if (match.Success)
                    {
                        _hubVersion = match.Groups[1].Value;
                        return;
                    }
                }
            }
            catch
            {
                // Ignore, use fallback
            }
            _hubVersion = "1.5.1";
        }

        #endregion
    }
}
