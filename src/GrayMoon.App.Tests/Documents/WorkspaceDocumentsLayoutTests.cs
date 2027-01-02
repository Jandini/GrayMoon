using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Documents;

/// <summary>
/// The structure of the Documents page that its script and stylesheet depend on. The test project renders no
/// components, so these read the markup.
/// </summary>
public sealed class WorkspaceDocumentsLayoutTests
{
    private static readonly string Markup = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.razor"));

    private static readonly string Reading = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.Reading.cs"));

    private static readonly string Script = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.razor.js"));

    private static readonly string Page = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceDocuments.razor.cs"));

    private static readonly string Grid = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "Documents", "DocumentsGrid.razor"));

    private static readonly string Viewer = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "Components", "GitChanges", "MarkdownDiffViewer.razor.js"));

    private static readonly string Styles = File.ReadAllText(
        Path.Combine(ConventionSource.AppDirectory, "wwwroot", "css", "documents.css"));

    /// <summary>The declarations of the first rule whose selector list is exactly this text.</summary>
    private static string Rule(string selectors)
    {
        var start = Styles.IndexOf(selectors.ReplaceLineEndings() + " {", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected the rule {selectors} in documents.css.");
        return Styles[start..Styles.IndexOf('}', start)];
    }

    /// <summary>
    /// Coming back to the page with a document open showed the list for a moment before the document. While the
    /// document of the last visit is opened again the document's pane is on screen as loading and the list is
    /// hidden; the state ends with the restore, and when the session is blocked or starts its first scan.
    /// </summary>
    [Fact]
    public void Coming_back_to_an_open_document_lands_on_the_document_and_never_shows_the_list_first()
    {
        Assert.Contains("_restoringDocument = view.DocumentPath is not null;", Page);
        Assert.Contains("private bool ShowsReader => IsReading || _restoringDocument;", Page);
        Assert.Contains("documents-stage__grid @(ShowsReader ? \"documents-stage__grid--hidden\" : null)", Markup);
        Assert.Contains("class=\"documents-reader__pane\" style=\"display: @(ShowsReader ? \"flex\" : \"none\")\"", Markup);
        Assert.Contains("@if (_isDocumentLoading || _restoringDocument)", Markup);

        var restore = Page[Page.IndexOf("private async Task RestoreViewAsync(", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("private void RememberView()", StringComparison.Ordinal)];
        var show = restore.IndexOf("await ShowAsync(", StringComparison.Ordinal);
        var after = restore.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(
            show >= 0 && after > show && restore.IndexOf("_restoringDocument = false;", StringComparison.Ordinal) > after,
            "The list comes back when the document could not be opened again.");

        var block = Page[Page.IndexOf("private void Block(string message)", StringComparison.Ordinal)..];
        Assert.Contains("_restoringDocument = false;", block[..block.IndexOf("StateHasChanged();", StringComparison.Ordinal)]);
    }

    /// <summary>
    /// Issue 611: a document opened from the list, the tree, a link or previous / next showed the scroll position
    /// of the document before it. The viewer now starts a document it is given by name at the top, and returns to
    /// where it was left only when it is asked to; the page asks for that for Back and Forward alone.
    /// </summary>
    [Fact]
    public void A_document_starts_at_the_top_and_only_back_and_forward_return_to_where_it_was_left()
    {
        Assert.Contains(
            "html, heading, loaded.Location.RelativePath, restorePosition: step == DocumentTrailStep.Jump, isolateDiagrams: false);", Reading);

        var setHtml = Viewer[Viewer.IndexOf("export async function setHtml(elementId, html, headingId, positionKey, restorePosition, isolateDiagrams)", StringComparison.Ordinal)..];
        setHtml = setHtml[..setHtml.IndexOf("\nexport ", 1, StringComparison.Ordinal)];
        var another = setHtml.IndexOf("if (typeof positionKey === 'string' && positionKey !== entry.positionKey)", StringComparison.Ordinal);
        var remember = setHtml.IndexOf("rememberPosition(entry);", StringComparison.Ordinal);
        var start = setHtml.IndexOf("startTop = restorePosition ? (entry.positions.get(positionKey) ?? 0) : 0;", StringComparison.Ordinal);
        var swap = setHtml.IndexOf("entry.el.innerHTML = html || '';", StringComparison.Ordinal);
        var top = setHtml.IndexOf("setScrollTop(entry, 0);", StringComparison.Ordinal);
        var diagrams = setHtml.IndexOf("renderMermaidIn(entry, isIsolated)", StringComparison.Ordinal);
        var restore = setHtml.IndexOf("setScrollTop(entry, startTop);", StringComparison.Ordinal);

        Assert.True(another >= 0 && remember > another && start > remember, "Another document: the place of the one on screen is stored first.");
        Assert.True(swap > start && top > swap, "The new document is at the top as soon as it is on screen.");
        Assert.True(diagrams > top && restore > diagrams, "A stored place is returned to after the diagrams have their height.");
    }

    /// <summary>
    /// Issue 611: the pane is hidden when the list returns, and a hidden element reports a scroll position of 0.
    /// The viewer follows the position as the document scrolls, and stores it when the document is cleared.
    /// </summary>
    [Fact]
    public void The_place_of_a_document_is_followed_while_it_scrolls_and_stored_when_it_is_closed()
    {
        Assert.Contains("entry.scrollTop = el.scrollTop;", Viewer);
        Assert.Contains("el.addEventListener('scroll', entry.onScroll, { passive: true });", Viewer);
        Assert.Contains("entry.el.removeEventListener('scroll', entry.onScroll);", Viewer);
        Assert.Contains("entry.positions.set(entry.positionKey, entry.scrollTop);", Viewer);

        var clear = Viewer[Viewer.IndexOf("export function clear(elementId, forgetPositions)", StringComparison.Ordinal)..];
        clear = clear[..clear.IndexOf("\nexport ", 1, StringComparison.Ordinal)];
        Assert.True(clear.IndexOf("rememberPosition(entry);", StringComparison.Ordinal) < clear.IndexOf("entry.el.innerHTML = '';", StringComparison.Ordinal));
        // Another Workspace or Feature has other documents under the same paths.
        Assert.Contains("await CloseReaderAsync(forgetPositions: true);", Reading);
    }

    /// <summary>Issue 611: the header of the grid and the bar of the tree next to it are one line.</summary>
    [Fact]
    public void The_grid_header_has_the_height_of_the_tree_bar()
    {
        var shared = Rule(".documents-reader__bar,\n.documents-tree-head,\n.documents-grid__head");

        Assert.Contains("height: calc(var(--side-control-height) + 1rem);", shared);
        Assert.Contains("box-sizing: border-box;", shared);
        Assert.DoesNotContain("height:", Rule(".documents-grid__head"));
    }

    /// <summary>Issue 611: the switch for the tree is in the header row of the grid, before the Name label.</summary>
    [Fact]
    public void The_tree_switch_of_the_list_is_in_the_grid_header_before_name()
    {
        var head = Grid.IndexOf("class=\"documents-grid__head\"", StringComparison.Ordinal);
        var start = Grid.IndexOf("@HeadStart", head, StringComparison.Ordinal);
        var name = Grid.IndexOf("@HeaderCell(DocumentSortColumn.Name", head, StringComparison.Ordinal);
        Assert.True(head >= 0 && start > head && name > start, "The header row shows HeadStart, then Name.");

        var fragment = Markup[Markup.IndexOf("<HeadStart>", StringComparison.Ordinal)..Markup.IndexOf("</HeadStart>", StringComparison.Ordinal)];
        Assert.Contains("@onclick=\"ToggleTreeAsync\"", fragment);
        Assert.Contains("bi bi-layout-sidebar", fragment);

        // Not next to the search box any more.
        var pageHeader = Markup[..Markup.IndexOf("class=\"grid-page-body\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("ToggleTreeAsync", pageHeader);
    }

    /// <summary>
    /// Issue 611: a folder clicked in the tree while the list is shown becomes the search. The tree follows the
    /// phrase without that folder, or it would shrink to the folder and no other one could be clicked.
    /// </summary>
    [Fact]
    public void A_folder_click_searches_that_folder_only_while_the_list_is_shown_and_the_tree_keeps_the_other_folders()
    {
        Assert.Contains("OnToggle=\"OnFolderClickAsync\"", Markup);

        var click = Reading[Reading.IndexOf("private async Task OnFolderClickAsync(DocumentTreeRow row)", StringComparison.Ordinal)..];
        click = click[..click.IndexOf("private void ToggleFolder", StringComparison.Ordinal)];
        Assert.Contains("ToggleFolder(row);", click);
        Assert.Contains("if (!IsReading)\n            await SearchFolderAsync(row.Path);".ReplaceLineEndings(), click.ReplaceLineEndings());

        Assert.Contains("var query = DocumentSearchMatcher.InFolder(phrase, folderPath);", Page);
        Assert.Contains("search.Query, _query, StringComparison.Ordinal) ? search.Phrase : _query;", Page);
        Assert.Contains("source = DocumentRowQuery.Apply(allRows, listQuery, statusFilter, column, descending);", Reading);
    }

    /// <summary>Issue 598: the tree is next to the list too, so it must not be inside the part only a document shows.</summary>
    [Fact]
    public void The_tree_column_is_outside_the_part_that_is_shown_only_with_a_document()
    {
        var splitter = Markup.IndexOf("id=\"documents-reader-splitter\"", StringComparison.Ordinal);
        var tree = Markup.IndexOf("documents-reader__tree", StringComparison.Ordinal);
        var grid = Markup.IndexOf("<DocumentsGrid", StringComparison.Ordinal);
        var pane = Markup.IndexOf("class=\"documents-reader__pane\"", StringComparison.Ordinal);

        Assert.True(splitter >= 0 && tree > splitter, "The tree column is the left side of the splitter.");
        Assert.True(grid > tree, "The list is to the right of the tree column, inside the splitter.");
        Assert.True(pane > grid, "The document pane comes after the list.");

        // The splitter itself is always shown; only the document pane depends on a document being open.
        var splitterTag = Markup[Markup.LastIndexOf('<', splitter)..Markup.IndexOf('>', splitter)];
        Assert.DoesNotContain("display:", splitterTag);
        var paneTag = Markup[pane..Markup.IndexOf('>', pane)];
        Assert.Contains("ShowsReader ? \"flex\" : \"none\"", paneTag);
    }

    [Fact]
    public void The_list_has_the_same_show_and_hide_tree_button_as_the_document_bar()
    {
        var toggles = Markup.Split("@onclick=\"ToggleTreeAsync\"").Length - 1;
        var icons = Markup.Split("bi bi-layout-sidebar").Length - 1;

        Assert.Equal(2, toggles);
        Assert.Equal(2, icons);
    }

    /// <summary>The text of one member of the page, up to the next member that starts at the same indentation.</summary>
    private static string Member(string signature)
    {
        var start = Page.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected {signature} in WorkspaceDocuments.razor.cs.");
        var end = Page.IndexOf("\n    }", start, StringComparison.Ordinal);
        return Page[start..end];
    }

    private static void AssertInOrder(string text, params string[] parts)
    {
        var position = -1;
        foreach (var part in parts)
        {
            var next = text.IndexOf(part, position + 1, StringComparison.Ordinal);
            Assert.True(next > position, $"Expected in this order: {part}");
            position = next;
        }
    }

    /// <summary>The header says what runs, else that the list is behind, else when it was scanned.</summary>
    [Fact]
    public void The_header_says_that_the_list_is_behind_before_it_says_when_it_was_scanned()
    {
        AssertInOrder(Markup, "@if (IsRefreshing)", "else if (BehindText is { } behind)", "title=\"@BehindTitle\"", "else if (IndexedText is { } indexed)");
        Assert.Contains("\"Changes found, refreshing soon\" : \"May be out of date\"", Page);
        Assert.DoesNotContain("Up to date", Page);
    }

    /// <summary>A Git status read beside the scan would be newer than it and start an automatic scan after every Refresh.</summary>
    [Fact]
    public void Refresh_scans_after_its_git_status_refresh_and_keeps_planned_scans_out()
    {
        AssertInOrder(
            Member("private async Task RefreshAsync()"),
            "_scheduler.Hold();", "await RefreshGitStatusAsync(", "await RunScanAsync(generation, contextId, ct, ScanCause.Refresh);", "_scheduler.Release();");
    }

    /// <summary>The timer fires on the thread pool: the due check, the context and the scan are read on the dispatcher.</summary>
    [Fact]
    public void A_planned_scan_is_checked_on_the_dispatcher_for_the_context_on_screen_and_a_new_session_drops_it()
    {
        AssertInOrder(
            Member("private void OnScanDue()"),
            "InvokeAsync(", "_selectedContextId is { } contextId", "_scheduler.IsScanDue()", "ScanCause.Planned");
        Assert.Contains("_scheduler.Reset();", Member("private async Task ResetSessionAsync()"));
    }

    [Fact]
    public void The_scheduler_hears_of_every_catalog_every_git_status_and_the_hidden_tab()
    {
        Assert.Contains("_scheduler.OnCatalogRead(snapshot.LastFullScanUtcTicks);", Member("private void ApplySnapshot("));
        Assert.Contains("_scheduler.OnGitStatus(overlay.NewestStatusUtcTicks);", Member("private async Task LoadOverlayAsync("));
        Assert.Contains("_scheduler.SetHidden(ActivityStateService.State == AppActivityState.Hidden);", Member("protected override async Task OnInitializedAsync()"));
        Assert.Contains("_scheduler.SetHidden(state == AppActivityState.Hidden)", Page);

        var dispose = Member("public async ValueTask DisposeAsync()");
        Assert.Contains("ActivityStateService.StateChanged -= OnActivityStateChanged;", dispose);
        Assert.Contains("_scheduler?.Dispose();", dispose);
    }

    /// <summary>
    /// A change during the first scan of a context was dropped, because its signal came before there was a list;
    /// and each signal restarted the wait before the read, so constant signals postponed it for as long as they came.
    /// </summary>
    [Fact]
    public void A_signal_before_the_list_is_there_is_kept_and_constant_signals_do_not_postpone_the_read()
    {
        var signal = Member("private async Task OnGitChangesSignalAsync()");
        AssertInOrder(signal, "_overlaySignalled = true;", "_overlayReadRunning || _phase != CatalogPhase.Ready", "return;");
        AssertInOrder(signal, "while (_overlaySignalled)", "await Task.Delay(300, ct);", "_overlaySignalled = false;", "await LoadOverlayAsync(");

        AssertInOrder(Member("private async Task LoadAsync()"), "_phase = CatalogPhase.Ready;", "await RebuildRowsAsync(generation);", "ReadMissedOverlaySignal();");
        AssertInOrder(Member("private async Task RunScanAsync("), "_phase = CatalogPhase.Ready;", "await RebuildRowsAsync(generation);", "ReadMissedOverlaySignal();");
    }

    /// <summary>A planned scan shows no toast, and the end of a scan is reported once, before its rows can start another.</summary>
    [Fact]
    public void Only_refresh_shows_a_toast_and_a_scan_ends_before_its_rows_are_built()
    {
        var scan = Member("private async Task RunScanAsync(");
        Assert.Contains("if (cause == ScanCause.Refresh)\n                        ToastService.Show(".ReplaceLineEndings(), scan.ReplaceLineEndings());
        AssertInOrder(scan, "_scheduler.OnScanStarted();", "await Operations.ScanAsync(", "ApplySnapshot(snapshot);", "failure = null;", "End();", "await RebuildRowsAsync(generation);");
    }

    /// <summary>The page shortcuts ask the page element, which the markup marks while a document is open.</summary>
    [Fact]
    public void The_script_and_the_markup_agree_on_how_an_open_document_is_marked()
    {
        Assert.Contains("IsReading ? \"documents-page--reading\" : null", Markup);
        Assert.Contains("root.classList.contains('documents-page--reading')", Script);
    }

    /// <summary>
    /// Issue 599: in full screen the page header is hidden, and the previous / next and Back / Forward buttons
    /// went with it. The document's bar shows them then, in front of the zoom buttons and divided from them.
    /// </summary>
    [Fact]
    public void In_full_screen_the_navigation_buttons_are_in_the_document_bar_before_zoom()
    {
        var bar = Markup.IndexOf("class=\"git-diff-chrome__actions\"", StringComparison.Ordinal);
        var expanded = Markup.IndexOf("@if (IsExpanded)", bar, StringComparison.Ordinal);
        var buttons = Markup.IndexOf("@NavigationButtons(\"git-diff-expand-btn\")", bar, StringComparison.Ordinal);
        var divider = Markup.IndexOf("documents-reader__divider", buttons, StringComparison.Ordinal);
        var zoom = Markup.IndexOf("bi bi-zoom-in", bar, StringComparison.Ordinal);

        Assert.True(bar >= 0 && expanded > bar, "The bar shows the buttons only in full screen.");
        Assert.True(buttons > expanded && divider > buttons && zoom > divider, "Navigation, a divider, then zoom.");
    }

    [Fact]
    public void The_header_and_the_document_bar_render_the_same_navigation_buttons()
    {
        Assert.Equal(2, Markup.Split("@NavigationButtons(").Length - 1);
        foreach (var handler in new[] { "WalkAsync(1)", "WalkAsync(-1)", "NavigateBackAsync", "NavigateForwardAsync" })
        {
            Assert.Equal(1, Markup.Split($"@onclick=\"{handler}\"").Length - 1 + Markup.Split($"@onclick=\"() => {handler}\"").Length - 1);
        }
    }

    /// <summary>Issue 600: every breadcrumb is a button that shows its place in the tree.</summary>
    [Fact]
    public void Every_breadcrumb_is_a_button_that_shows_its_place_in_the_tree()
    {
        var crumbs = Markup.IndexOf("class=\"documents-reader__crumbs\"", StringComparison.Ordinal);
        var crumb = Markup.IndexOf("class=\"documents-reader__crumb\"", crumbs, StringComparison.Ordinal);
        var tag = Markup[Markup.LastIndexOf('<', crumb)..Markup.IndexOf("</button>", crumb, StringComparison.Ordinal)];

        Assert.StartsWith("<button type=\"button\"", tag);
        Assert.Contains("@onclick=\"() => ShowCrumbInTreeAsync(target)\"", tag);
    }

    /// <summary>The tree rows are virtualized: the script is given the position of the row, not a path to look up.</summary>
    [Fact]
    public void The_tree_is_scrolled_by_row_position()
    {
        Assert.Contains("export function revealTreeRow(root, index, rowCount, rowHeight, toTop)", Script);
        Assert.DoesNotContain("data-tree-path=\"${", Script);
    }

    /// <summary>
    /// Issue 601: the target button puts the open document at the top of the tree panel; before, the row was only
    /// brought into view and could stay at the bottom edge. Opening a document still only keeps it in view.
    /// </summary>
    [Fact]
    public void The_target_button_asks_for_the_top_of_the_panel_and_opening_a_document_does_not()
    {
        var locate = Reading[Reading.IndexOf("private async Task LocateCurrentInTreeAsync()", StringComparison.Ordinal)..];
        locate = locate[..locate.IndexOf("private bool IsInTree", StringComparison.Ordinal)];

        Assert.Contains("RevealInTree(current.RelativePath, toTop: true);", locate);
        Assert.Contains("ShowWholeTreeAsync(currentToTop: true);", locate);
        Assert.Contains("RevealInTree(loaded.Location.RelativePath);", Reading);
        Assert.Contains("if (toTop || top < tree.scrollTop)", Script);
    }

    /// <summary>The body of a member of the reading half of the page.</summary>
    private static string ReadingMember(string signature)
    {
        // The checkout has CRLF on Windows and LF on Linux.
        var reading = Reading.ReplaceLineEndings("\n");
        var start = reading.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected {signature} in WorkspaceDocuments.Reading.cs.");
        var end = reading.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return reading[start..end];
    }

    /// <summary>A document that changes on disk is reloaded without the loading panel, and not at all when it reads the same.</summary>
    [Fact]
    public void A_reload_in_place_shows_no_loading_panel_and_does_not_call_the_viewer_for_the_same_content()
    {
        var reload = ReadingMember("private async Task ReloadInPlaceAsync()");
        AssertInOrder(reload, "await ReadDocumentAsync(", "if (loaded.ShowsTheSameAs(shown))", "return;", "await viewer.UpdateHtmlAsync(");
        Assert.DoesNotContain("_isDocumentLoading = ", reload);
        Assert.DoesNotContain("SetHtmlAsync", reload);
        Assert.DoesNotContain("ToastService", reload);
        Assert.DoesNotContain("The Git status of this document changed", Markup);
    }

    /// <summary>What the user does while a reload runs wins, and the change is read again instead of being lost.</summary>
    [Fact]
    public void A_reload_that_finishes_after_another_document_was_opened_is_dropped()
    {
        var reload = ReadingMember("private async Task ReloadInPlaceAsync()");
        AssertInOrder(reload, "if (version == _readVersion && IsStillShown(generation))", "_reloads.Signal();", "return true;");
        AssertInOrder(
            reload, "await ReadDocumentAsync(", "if (Superseded())", "await RenderAsync(", "if (Superseded())",
            "await viewer.UpdateHtmlAsync(", "if (Superseded() || !updated)", "return;", "_loaded = loaded;");
        // It reads for the document that is open; it is not itself a newer choice.
        Assert.DoesNotContain("++_readVersion", reload);
    }

    /// <summary>A clean document that is edited has a Changes mode from then on, but does not switch to it by itself.</summary>
    [Fact]
    public void A_reload_keeps_the_mode_that_is_on_screen()
    {
        AssertInOrder(ReadingMember("private async Task ReloadInPlaceAsync()"), "ModeFor(loaded, EffectiveMode)", "await RenderAsync(loaded, mode,", "_heldMode = mode;");
        Assert.Contains("var mode = _heldMode ?? _mode;", Reading);
        // The mode buttons and another document end it.
        AssertInOrder(ReadingMember("private async Task SetModeAsync("), "_mode = mode;", "_heldMode = null;");
        AssertInOrder(ReadingMember("private async Task<ShowOutcome> ShowAsync("), "step == DocumentTrailStep.Replace ? _heldMode : null", "_heldMode = heldMode;");
        Assert.Contains("_heldMode = null;", ReadingMember("private async Task CloseReaderAsync("));
    }

    [Fact]
    public void A_deleted_document_keeps_its_text_under_a_notice_and_one_failure_is_not_reported()
    {
        AssertInOrder(ReadingMember("private async Task ReloadInPlaceAsync()"), "loaded.IsDeletion && !shown.IsDeletion", "await OnReloadFailedAsync(", "return;");
        AssertInOrder(ReadingMember("private async Task OnReloadFailedAsync("), "if (++_failedReloads == 1)", "_reloads.Signal();", "return;", "This document was deleted.");
        Assert.Contains("@if (_documentNotice is { } documentNotice)", Markup);
    }

    [Fact]
    public void The_open_document_is_read_after_a_signal_of_its_own_repository_and_after_the_rows()
    {
        AssertInOrder(
            Member("private async Task OnGitChangesSignalAsync()"),
            "_signalledRepositories.ToHashSet();", "await RebuildRowsAsync(generation);", "signalled.Contains(owner.RepositoryId)", "_reloads.Signal();");
        Assert.Contains("_signalledRepositories.Clear();", Member("private async Task ResetSessionAsync()"));
        Assert.Contains("_reloads?.Dispose();", Member("public async ValueTask DisposeAsync()"));
        Assert.Contains("_reloads.SetHidden(state == AppActivityState.Hidden);", Page);
        Assert.Contains("OnUpdateWanted=\"() => _reloads.Signal()\"", Markup);
    }
}
