using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DocFileKuu.Integration;

namespace DocFileKuu;

internal sealed record ActiveFilterChipVm(string DisplayChip, SearchFilterItem Filter);
internal sealed record SuggestedOptionVm(string DisplayText, SearchOptionChipDto Chip);
internal sealed record FactBadgeVm(string DocumentId, string FactId, string Label);
internal sealed record GroupPeerRowVm(string OwnerDocumentId, string GroupId, string PeerDocumentId, string Label, string OpenPeerLabel, string LeaveGroupLabel);
internal sealed record AttachmentRowVm(string AttachmentDocumentId, string Label, string OpenAttachmentLabel, string DetachLabel);

internal sealed class DocumentCardVm
{
    public required string Id { get; init; }
    public string EditableHeading { get; set; } = "";
    public string EditableSummary { get; set; } = "";
    public string NewCategoryText { get; set; } = "";
    public required string MetaLine { get; init; }
    public required string OpenButtonLabel { get; init; }
    public required string HistoryButtonLabel { get; init; }
    public required string SaveEditButtonLabel { get; init; }
    public required string AddCategoryButtonLabel { get; init; }
    public required List<FactBadgeVm> FactBadges { get; init; }
    public required List<GroupPeerRowVm> GroupItems { get; init; }
    public required List<AttachmentRowVm> AttachmentItems { get; init; }
}

internal sealed class StagingCardVm
{
    public required string Id { get; init; }
    public required string HeaderTitle { get; init; }
    public required string StatusDescription { get; init; }
    public bool IsDocumentCandidate { get; set; }
    public required string IsDocCheckboxLabel { get; init; }
    public string EditableHeading { get; set; } = "";
    public string EditableSummary { get; set; } = "";
    public required string RelationshipStatusLine { get; init; }
    public required string ClearRelationBtnLabel { get; init; }
    public required Visibility ClearRelationVisibility { get; init; }
}

public partial class MainWindow : Window
{
    private const string DragDocFormat = "DocFileKuu.DocumentId";
    private const string DragStagingFormat = "DocFileKuu.StagingId";
    private const string DragStagingIsDocFormat = "DocFileKuu.StagingIsDoc";

    private readonly DispatcherTimer pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer sliderDebounce = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationToken lifetime;

    private readonly List<SearchFilterItem> selectedFilters = [];
    private string? activeTimePreset;
    private DateOnly? vaultMinDate;
    private DateOnly? vaultMaxDate;
    private bool suppressSliderEvents;

    private long lastSeenStateRevision = -1;
    private long lastAppliedPushSearchRevision = -1;
    private bool polling;
    private Point dragStartPoint;
    private VaultSettingsDto? latestSettings;

    public MainWindow()
    {
        lifetime = closed.Token;
        InitializeComponent();
        ApplyLocalizedText();

        pollTimer.Tick += PollTimer_Tick;
        sliderDebounce.Tick += SliderDebounce_Tick;
        Loaded += MainWindow_Loaded;
    }

    internal void FocusStagingTab()
    {
        MainTabControl.SelectedItem = StagingTab;
    }

    private void ApplyLocalizedText()
    {
        Title = Heading.Text = UiText.Get("AppTitle");
        StateLabel.Text = UiText.Get("HostReady");
        OpenVaultFolderBtn.Content = UiText.Get("OpenVaultFolder");
        OpenStagingFolderBtn.Content = UiText.Get("OpenStagingFolder");
        NewWindowButton.Content = UiText.Get("NewWindow");
        SettingsBtn.Content = UiText.Get("SettingsButton");
        Reconnect.Content = UiText.Get("Reconnect");

        SearchTab.Header = UiText.Get("TabSearch");
        StagingTab.Header = UiText.Get("TabStaging");
        ResetSearchBtn.Content = UiText.Get("ResetSearchButton");
        TimeRangeEnableCheck.Content = UiText.Get("TimeFilterLabel");
        TimeRangeDisplay.Text = UiText.Get("AllPeriodsLabel");
        DocCandidatesHeading.Text = UiText.Get("DocumentCandidatesHeading");
        GroupSelectedDocsBtn.Content = UiText.Get("GroupSelectedButton");
        AttachableListLabel.Text = UiText.Get("AttachableFilesHeading");
        NextStepBtn.Content = UiText.Get("NextStepButton");

        StagingGuideText.Text = UiText.Get("StagingGuideNotice");
        RefreshStagingBtn.Content = UiText.Get("RefreshStagingButton");
        RetryAiStagingBtn.Content = UiText.Get("RetryAiAnalysisButton");
        CommitStagingOkBtn.Content = UiText.Get("CommitOkButton");
    }

    private void NewWindow_Executed(object sender, ExecutedRoutedEventArgs e) =>
        ((App)Application.Current).ShowNewWindow();

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        pollTimer.Start();
        await PollSnapshotAsync(forceReloadLists: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        pollTimer.Stop();
        sliderDebounce.Stop();
        pollTimer.Tick -= PollTimer_Tick;
        sliderDebounce.Tick -= SliderDebounce_Tick;
        closed.Cancel();
        closed.Dispose();
        base.OnClosed(e);
    }

    private async void PollTimer_Tick(object? sender, EventArgs e) =>
        await PollSnapshotAsync(forceReloadLists: false);

    private void ShowNotice(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
            NoticeText.Text = "";
        }
        else
        {
            NoticeText.Text = message;
            NoticeBanner.Visibility = Visibility.Visible;
        }
    }

    private bool IsTypingInCardField() =>
        Keyboard.FocusedElement is TextBox tb && tb != SearchQueryBox;

    private async Task PollSnapshotAsync(bool forceReloadLists)
    {
        if (polling || lifetime.IsCancellationRequested) return;
        polling = true;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, snap) = await client.CallWithPayloadAsync<object, HostSnapshotDto>("GetSnapshot", null, lifetime);
            if (lifetime.IsCancellationRequested) return;

            if (!reply.Success || snap is null)
            {
                StateLabel.Text = reply.Message;
                return;
            }

            latestSettings = snap.Settings;
            var aiBadge = snap.Settings.ApiKeyConfigured ? UiText.Get("AiReadyShort") : UiText.Get("AiUnconfiguredShort");
            StateLabel.Text = string.Format(UiText.Get("HeaderStatusSummaryFormat"), snap.TotalDocumentCount, aiBadge);
            StagingTab.Header = snap.StagingCount > 0
                ? $"{UiText.Get("TabStaging")} ({snap.StagingCount})"
                : UiText.Get("TabStaging");

            if (snap.PushedSearchResult is not null && snap.PushedSearchResult.SearchStateRevision > lastAppliedPushSearchRevision)
            {
                lastAppliedPushSearchRevision = snap.PushedSearchResult.SearchStateRevision;
                BindSearchResult(snap.PushedSearchResult);
            }

            if (forceReloadLists || (snap.StateRevision != lastSeenStateRevision && !IsTypingInCardField()))
            {
                lastSeenStateRevision = snap.StateRevision;
                await ReloadStagingListAsync();
                await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested)
                StateLabel.Text = UiText.Get("HostStopped");
        }
        finally
        {
            polling = false;
        }
    }

    private async Task ReloadStagingListAsync()
    {
        var client = new HostClient(App.Options);
        var (reply, items) = await client.CallWithPayloadAsync<object, List<StagingItemDto>>("ListStaging", null, lifetime);
        if (!reply.Success || items is null || lifetime.IsCancellationRequested) return;

        var vms = items.Select(item =>
        {
            var kindText = item.LinkedDocumentId is not null ? UiText.Get("StagingKindEditCopy") :
                item.IsFolder ? UiText.Get("StagingKindFolderZip") :
                item.IsDocumentCandidate ? UiText.Get("StagingKindDocument") : UiText.Get("StagingKindNonDocument");

            var stateText = item.AnalysisState switch
            {
                "analyzing" => UiText.Get("AnalysisRunning"),
                "completed" => UiText.Get("AnalysisCompleted"),
                "skipped_offline" => string.IsNullOrWhiteSpace(item.AnalysisErrorMessage) ? UiText.Get("AiNotConfigured") : item.AnalysisErrorMessage,
                "failed" => string.IsNullOrWhiteSpace(item.AnalysisErrorMessage) ? UiText.Get("AiOfflineOrFailed") : item.AnalysisErrorMessage,
                _ => UiText.Get("AnalysisPending")
            };

            string relLine;
            var hasRel = false;
            if (!string.IsNullOrWhiteSpace(item.TargetParentId))
            {
                relLine = string.Format(UiText.Get("StagingAttachedToFormat"), item.TargetParentId);
                hasRel = true;
            }
            else if (!string.IsNullOrWhiteSpace(item.PendingGroupKey))
            {
                relLine = string.Format(UiText.Get("StagingGroupedWithFormat"), item.PendingGroupKey);
                hasRel = true;
            }
            else if (!item.IsDocumentCandidate && item.LinkedDocumentId is null)
            {
                relLine = UiText.Get("NonDocUnassignedNotice");
            }
            else
            {
                relLine = UiText.Get("StagingDragHint");
            }

            return new StagingCardVm
            {
                Id = item.Id,
                HeaderTitle = $"{item.FileName}  [{kindText}]",
                StatusDescription = stateText,
                IsDocumentCandidate = item.IsDocumentCandidate,
                IsDocCheckboxLabel = UiText.Get("TreatAsDocumentCheck"),
                EditableHeading = item.Heading,
                EditableSummary = item.Summary,
                RelationshipStatusLine = relLine,
                ClearRelationBtnLabel = UiText.Get("ClearRelationButton"),
                ClearRelationVisibility = hasRel ? Visibility.Visible : Visibility.Collapsed
            };
        }).ToList();

        StagingListBox.ItemsSource = vms;
    }

    private (string? FromIso, string? ToIso) GetActiveSliderDates()
    {
        if (TimeRangeEnableCheck.IsChecked != true || vaultMinDate is null || vaultMaxDate is null)
            return (null, null);

        var totalDays = Math.Max(0, vaultMaxDate.Value.DayNumber - vaultMinDate.Value.DayNumber);
        var startRatio = Math.Min(TimeStartSlider.Value, TimeEndSlider.Value) / 100.0;
        var endRatio = Math.Max(TimeStartSlider.Value, TimeEndSlider.Value) / 100.0;
        var fromDate = vaultMinDate.Value.AddDays((int)Math.Round(totalDays * startRatio));
        var toDate = vaultMinDate.Value.AddDays((int)Math.Round(totalDays * endRatio));
        return (fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"));
    }

    private async Task RunSearchAsync(bool useAi, bool refreshOptionsForNext)
    {
        var (fromIso, toIso) = GetActiveSliderDates();
        var queryText = SearchQueryBox.Text.Trim();
        var input = new SearchQueryInput(
            NaturalLanguageText: useAi ? queryText : (refreshOptionsForNext ? queryText : null),
            SelectedFilters: selectedFilters.ToList(),
            TimeFromIso: fromIso,
            TimeToIso: toIso,
            TimePreset: activeTimePreset,
            UseAiInterpretation: useAi && !string.IsNullOrWhiteSpace(queryText),
            RefreshOptionsForNextStep: refreshOptionsForNext,
            PushToGui: false,
            Limit: 50);

        var client = new HostClient(App.Options);
        var (reply, result) = await client.CallWithPayloadAsync<SearchQueryInput, SearchResultDto>("SearchDocuments", input, lifetime);
        if (lifetime.IsCancellationRequested) return;

        if (!reply.Success)
        {
            ShowNotice(reply.Message);
            return;
        }

        ShowNotice(null);
        if (result is not null)
        {
            if (useAi && !string.IsNullOrWhiteSpace(queryText))
            {
                // Merge any newly resolved AI filters into the window's active filter list
                selectedFilters.Clear();
                selectedFilters.AddRange(result.ActiveFilters);
                SearchQueryBox.Text = "";
            }
            BindSearchResult(result);
        }
    }

    private void BindSearchResult(SearchResultDto res)
    {
        if (DateOnly.TryParse(res.MinDocumentDateIso, out var minD) && DateOnly.TryParse(res.MaxDocumentDateIso, out var maxD))
        {
            vaultMinDate = minD;
            vaultMaxDate = maxD;
            UpdateTimeRangeText();
        }

        var activeChips = new List<ActiveFilterChipVm>();
        if (!string.IsNullOrWhiteSpace(activeTimePreset))
        {
            var presetLabel = activeTimePreset == "recent" ? UiText.Get("ChipRecent") : UiText.Get("ChipSlightlyAgo");
            activeChips.Add(new ActiveFilterChipVm($"{presetLabel}  ×", new SearchFilterItem("__TIME_PRESET__")));
        }
        activeChips.AddRange(selectedFilters.Select(f => new ActiveFilterChipVm($"{f.Label}  ×", f)));
        ActiveFiltersControl.ItemsSource = activeChips;

        SuggestedOptionsControl.ItemsSource = res.SuggestedOptions
            .Select(o => new SuggestedOptionVm(
                o.DocumentCount > 0 ? $"{o.Label} ({o.DocumentCount})" : o.Label,
                o))
            .ToList();

        DocCandidatesHeading.Text = string.Format(UiText.Get("DocumentCandidatesCountFormat"), res.TotalMatchingCount);

        DocumentsListBox.ItemsSource = res.Documents.Select(d =>
        {
            var dateStr = DateTimeOffset.TryParse(d.UpdatedAt, out var dto)
                ? dto.ToLocalTime().ToString("yyyy/MM/dd HH:mm")
                : d.UpdatedAt;
            var appText = string.IsNullOrWhiteSpace(d.AssociatedAppName) ? d.Extension : $"{d.Extension} ({d.AssociatedAppName})";
            var editingFlag = d.IsEditingInStaging ? $"  [{UiText.Get("EditingBadge")}]" : "";

            var badges = d.Classifications.Select(c =>
            {
                var srcMark = c.Source == "human" ? UiText.Get("SourceHumanShort") : UiText.Get("SourceAiShort");
                var text = c.RelationName == "一種である" && string.IsNullOrWhiteSpace(c.DisplayValue)
                    ? $"{c.CategoryName} [{srcMark}]"
                    : !string.IsNullOrWhiteSpace(c.DisplayValue)
                        ? $"{c.CategoryName}・{c.RelationName}: {c.DisplayValue} [{srcMark}]"
                        : $"{c.CategoryName}・{c.RelationName} [{srcMark}]";
                return new FactBadgeVm(d.Id, c.Id, text);
            }).ToList();

            var groups = d.GroupMembers.Select(g => new GroupPeerRowVm(
                OwnerDocumentId: d.Id,
                GroupId: g.GroupId,
                PeerDocumentId: g.DocumentId,
                Label: string.Format(UiText.Get("GroupPeerFormat"), g.Heading, g.Extension),
                OpenPeerLabel: UiText.Get("OpenAction"),
                LeaveGroupLabel: UiText.Get("LeaveGroupAction"))).ToList();

            var atts = d.Attachments.Select(a => new AttachmentRowVm(
                AttachmentDocumentId: a.DocumentId,
                Label: string.Format(UiText.Get("AttachmentItemFormat"), a.Heading, a.FileName),
                OpenAttachmentLabel: UiText.Get("OpenAction"),
                DetachLabel: UiText.Get("DetachToStagingAction"))).ToList();

            return new DocumentCardVm
            {
                Id = d.Id,
                EditableHeading = d.Heading,
                EditableSummary = d.Summary,
                MetaLine = $"{dateStr}  |  v{d.CurrentVersionNo}  |  {d.FileName}  |  {appText}{editingFlag}",
                OpenButtonLabel = UiText.Get("OpenAction"),
                HistoryButtonLabel = UiText.Get("HistoryAction"),
                SaveEditButtonLabel = UiText.Get("SaveMetadataAction"),
                AddCategoryButtonLabel = UiText.Get("AddCategoryAction"),
                FactBadges = badges,
                GroupItems = groups,
                AttachmentItems = atts
            };
        }).ToList();

        AttachableNonDocsControl.ItemsSource = res.AttachableStagingNonDocuments;
        AttachableStripPanel.Visibility = res.AttachableStagingNonDocuments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTimeRangeText()
    {
        if (TimeRangeEnableCheck.IsChecked != true)
        {
            TimeRangeDisplay.Text = UiText.Get("AllPeriodsLabel");
            return;
        }
        var (f, t) = GetActiveSliderDates();
        TimeRangeDisplay.Text = (f is not null && t is not null) ? $"{f} 〜 {t}" : UiText.Get("AllPeriodsLabel");
    }

    private async void OptionChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SearchOptionChipDto chip }) return;

        if (chip.Kind == "time_preset" && !string.IsNullOrWhiteSpace(chip.TimePreset))
        {
            activeTimePreset = chip.TimePreset;
        }
        else
        {
            var filter = new SearchFilterItem(
                Label: chip.Label,
                CategoryId: chip.CategoryId,
                CategoryName: chip.CategoryName,
                RelationTypeId: chip.RelationTypeId,
                RelationName: chip.RelationName,
                ValueText: chip.ValueText);
            if (!selectedFilters.Any(x => x.Label == filter.Label))
                selectedFilters.Add(filter);
        }

        // Immediate SQLite narrowing without invoking AI (F-12, F-39)
        await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
    }

    private async void RemoveActiveFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SearchFilterItem filter }) return;
        if (filter.Label == "__TIME_PRESET__")
            activeTimePreset = null;
        else
            selectedFilters.Remove(filter);

        await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
    }

    private async void NextStepBtn_Click(object sender, RoutedEventArgs e)
    {
        NextStepBtn.IsEnabled = false;
        try
        {
            var hasLanguage = !string.IsNullOrWhiteSpace(SearchQueryBox.Text);
            await RunSearchAsync(useAi: hasLanguage, refreshOptionsForNext: true);
        }
        finally
        {
            NextStepBtn.IsEnabled = true;
        }
    }

    private void SearchQueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            NextStepBtn_Click(sender, new RoutedEventArgs());
        }
    }

    private async void ResetSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchQueryBox.Text = "";
        selectedFilters.Clear();
        activeTimePreset = null;
        suppressSliderEvents = true;
        TimeRangeEnableCheck.IsChecked = false;
        TimeStartSlider.Value = 0;
        TimeEndSlider.Value = 100;
        suppressSliderEvents = false;
        UpdateTimeRangeText();
        ShowNotice(null);
        await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
    }

    private void TimeRangeChanged(object sender, RoutedEventArgs e)
    {
        if (suppressSliderEvents) return;
        UpdateTimeRangeText();
        sliderDebounce.Stop();
        sliderDebounce.Start();
    }

    private void TimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || suppressSliderEvents) return;
        if (TimeRangeEnableCheck.IsChecked != true)
        {
            suppressSliderEvents = true;
            TimeRangeEnableCheck.IsChecked = true;
            suppressSliderEvents = false;
        }
        UpdateTimeRangeText();
        sliderDebounce.Stop();
        sliderDebounce.Start();
    }

    private async void SliderDebounce_Tick(object? sender, EventArgs e)
    {
        sliderDebounce.Stop();
        await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
    }

    private void DocumentsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        GroupSelectedDocsBtn.IsEnabled = DocumentsListBox.SelectedItems.Count >= 2;
    }

    private async void GroupSelectedDocsBtn_Click(object sender, RoutedEventArgs e)
    {
        var ids = DocumentsListBox.SelectedItems.OfType<DocumentCardVm>().Select(v => v.Id).Distinct().ToList();
        if (ids.Count < 2) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<ManageGroupInput, object>(
                "ManageGroup", new ManageGroupInput("create", ids[0], DocumentIds: ids), lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    // Drag & Drop between Document Cards (including across multiple MainWindows!) and Staging Non-Docs
    private void DocCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        dragStartPoint = e.GetPosition(null);

    private void DocCard_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || e.OriginalSource is TextBox or Button) return;
        var diff = dragStartPoint - e.GetPosition(null);
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        if (sender is Border { Tag: string docId })
        {
            var data = new DataObject();
            data.SetData(DragDocFormat, docId);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Link | DragDropEffects.Move);
        }
    }

    private void StagingNonDocChip_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (sender is Border { Tag: string stgId })
        {
            var data = new DataObject();
            data.SetData(DragStagingFormat, stgId);
            data.SetData(DragStagingIsDocFormat, false);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        }
    }

    private void DocCard_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragDocFormat) || e.Data.GetDataPresent(DragStagingFormat))
            e.Effects = DragDropEffects.Link;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void DocCard_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Border { Tag: string targetDocId }) return;
        var client = new HostClient(App.Options);
        try
        {
            if (e.Data.GetDataPresent(DragDocFormat) && e.Data.GetData(DragDocFormat) is string sourceDocId && sourceDocId != targetDocId)
            {
                var explicitAttach = Keyboard.Modifiers.HasFlag(ModifierKeys.Control | ModifierKeys.Shift);
                if (explicitAttach)
                {
                    var (reply, _) = await client.CallWithPayloadAsync<ManageAttachmentInput, object>(
                        "ManageAttachment", new ManageAttachmentInput(sourceDocId, targetDocId), lifetime);
                    if (!reply.Success) ShowNotice(reply.Message);
                }
                else
                {
                    // Normal document-to-document drop creates or joins an equal peer group (Section 7.3 & 22 F-01/F-02/F-03)
                    var (reply, _) = await client.CallWithPayloadAsync<ManageGroupInput, object>(
                        "ManageGroup", new ManageGroupInput("add", targetDocId, SecondaryDocumentId: sourceDocId), lifetime);
                    if (!reply.Success) ShowNotice(reply.Message);
                }
                await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
            }
            else if (e.Data.GetDataPresent(DragStagingFormat) && e.Data.GetData(DragStagingFormat) is string stgId)
            {
                await client.CallWithPayloadAsync<ManageAttachmentInput, object>(
                    "ManageAttachment", new ManageAttachmentInput(stgId, targetDocId), lifetime);
                await client.CallWithPayloadAsync<CommitStagingInput, CommitStagingResultDto>(
                    "CommitStaging", new CommitStagingInput([stgId]), lifetime);
                await ReloadStagingListAsync();
                await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
            }
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void OpenDocEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string docId }) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<OpenForEditInput, OpenForEditResultDto>(
                "OpenForEdit", new OpenForEditInput(docId, LaunchExternalApp: true), lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else await PollSnapshotAsync(forceReloadLists: true);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void ShowDocHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string docId }) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, detail) = await client.CallWithPayloadAsync<string, DocumentDetailDto>("GetDocumentDetail", docId, lifetime);
            if (!reply.Success || detail is null)
            {
                ShowNotice(reply.Message);
                return;
            }
            var win = new HistoryWindow(client, detail) { Owner = this };
            if (win.ShowDialog() == true)
                await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void SaveDocInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DocumentCardVm vm }) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<UpdateDocumentMetadataInput, DocumentCardDto>(
                "UpdateDocumentMetadata",
                new UpdateDocumentMetadataInput(vm.Id, Heading: vm.EditableHeading, Summary: vm.EditableSummary),
                lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void AddDocCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DocumentCardVm vm } || string.IsNullOrWhiteSpace(vm.NewCategoryText)) return;
        try
        {
            var fact = new ClassificationFactDto("", "", vm.NewCategoryText.Trim(), "", "一種である", "none", Source: "human");
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<UpdateDocumentMetadataInput, DocumentCardDto>(
                "UpdateDocumentMetadata",
                new UpdateDocumentMetadataInput(vm.Id, UpsertClassifications: [fact]),
                lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void RemoveDocFact_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FactBadgeVm badge }) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<UpdateDocumentMetadataInput, DocumentCardDto>(
                "UpdateDocumentMetadata",
                new UpdateDocumentMetadataInput(badge.DocumentId, RemoveClassificationIds: [badge.FactId]),
                lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void RemoveFromGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GroupPeerRowVm row }) return;
        try
        {
            var client = new HostClient(App.Options);
            await client.CallWithPayloadAsync<ManageGroupInput, object>(
                "ManageGroup", new ManageGroupInput("remove", row.PeerDocumentId, GroupId: row.GroupId), lifetime);
            await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void DetachAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string attDocId }) return;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, _) = await client.CallWithPayloadAsync<ManageAttachmentInput, object>(
                "ManageAttachment", new ManageAttachmentInput(attDocId, DetachToStaging: true), lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            await ReloadStagingListAsync();
            await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    // Staging Tab Events & Drag/Drop
    private void StagingCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        dragStartPoint = e.GetPosition(null);

    private void StagingCard_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || e.OriginalSource is TextBox or Button or CheckBox) return;
        var diff = dragStartPoint - e.GetPosition(null);
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        if (sender is Border { DataContext: StagingCardVm vm })
        {
            var data = new DataObject();
            data.SetData(DragStagingFormat, vm.Id);
            data.SetData(DragStagingIsDocFormat, vm.IsDocumentCandidate);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Link | DragDropEffects.Move);
        }
    }

    private void StagingCard_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragStagingFormat) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private async void StagingCard_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Border { DataContext: StagingCardVm targetVm } || !targetVm.IsDocumentCandidate) return;
        if (!e.Data.GetDataPresent(DragStagingFormat) || e.Data.GetData(DragStagingFormat) is not string sourceId || sourceId == targetVm.Id)
            return;

        var sourceIsDoc = e.Data.GetDataPresent(DragStagingIsDocFormat) && e.Data.GetData(DragStagingIsDocFormat) is true;
        var explicitAttach = Keyboard.Modifiers.HasFlag(ModifierKeys.Control | ModifierKeys.Shift);
        var client = new HostClient(App.Options);
        try
        {
            if (!sourceIsDoc || explicitAttach)
            {
                await client.CallWithPayloadAsync<UpdateStagingDraftInput, StagingItemDto>(
                    "UpdateStagingDraft", new UpdateStagingDraftInput(sourceId, TargetParentId: targetVm.Id), lifetime);
            }
            else
            {
                await client.CallWithPayloadAsync<UpdateStagingDraftInput, StagingItemDto>(
                    "UpdateStagingDraft", new UpdateStagingDraftInput(sourceId, PartnerStagingOrDocIdForGroup: targetVm.Id), lifetime);
            }
            await ReloadStagingListAsync();
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void StagingIsDoc_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: StagingCardVm vm }) return;
        try
        {
            var client = new HostClient(App.Options);
            await client.CallWithPayloadAsync<UpdateStagingDraftInput, StagingItemDto>(
                "UpdateStagingDraft", new UpdateStagingDraftInput(vm.Id, IsDocumentCandidate: vm.IsDocumentCandidate), lifetime);
            await ReloadStagingListAsync();
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void StagingDraftField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: StagingCardVm vm }) return;
        try
        {
            var client = new HostClient(App.Options);
            await client.CallWithPayloadAsync<UpdateStagingDraftInput, StagingItemDto>(
                "UpdateStagingDraft",
                new UpdateStagingDraftInput(vm.Id, Heading: vm.EditableHeading, Summary: vm.EditableSummary),
                lifetime);
        }
        catch { }
    }

    private async void ClearStagingRelation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: StagingCardVm vm }) return;
        try
        {
            var client = new HostClient(App.Options);
            await client.CallWithPayloadAsync<UpdateStagingDraftInput, StagingItemDto>(
                "UpdateStagingDraft",
                new UpdateStagingDraftInput(vm.Id, ClearTargetParent: true, ClearPendingGroup: true),
                lifetime);
            await ReloadStagingListAsync();
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void RefreshStagingBtn_Click(object sender, RoutedEventArgs e) =>
        await ReloadStagingListAsync();

    private async void RetryAiStagingBtn_Click(object sender, RoutedEventArgs e)
    {
        RetryAiStagingBtn.IsEnabled = false;
        try
        {
            var client = new HostClient(App.Options);
            var reply = await client.CallAsync("RetryStagingAnalysis", lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
            else ShowNotice(null);
            await ReloadStagingListAsync();
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { RetryAiStagingBtn.IsEnabled = true; }
    }

    private async void CommitStagingOkBtn_Click(object sender, RoutedEventArgs e)
    {
        CommitStagingOkBtn.IsEnabled = false;
        try
        {
            var client = new HostClient(App.Options);
            var (reply, res) = await client.CallWithPayloadAsync<CommitStagingInput, CommitStagingResultDto>(
                "CommitStaging", new CommitStagingInput(), lifetime);
            if (!reply.Success)
            {
                ShowNotice(reply.Message);
                return;
            }
            if (res is { Warnings.Count: > 0 })
                ShowNotice(string.Join("\n", res.Warnings));
            else
                ShowNotice(null);

            await ReloadStagingListAsync();
            await RunSearchAsync(useAi: false, refreshOptionsForNext: false);
            MainTabControl.SelectedItem = SearchTab;
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { CommitStagingOkBtn.IsEnabled = true; }
    }

    private async void OpenVaultFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var client = new HostClient(App.Options);
            await client.EnsureStartedAsync(lifetime);
            var reply = await client.CallAsync("OpenVaultFolder", lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void OpenStagingFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var client = new HostClient(App.Options);
            await client.EnsureStartedAsync(lifetime);
            var reply = await client.CallAsync("OpenStagingFolder", lifetime);
            if (!reply.Success) ShowNotice(reply.Message);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var client = new HostClient(App.Options);
            await client.EnsureStartedAsync(lifetime);
            var (_, snap) = await client.CallWithPayloadAsync<object, HostSnapshotDto>("GetSnapshot", null, lifetime);
            if (snap is null) return;
            var dlg = new SettingsWindow(client, snap.Settings) { Owner = this };
            if (dlg.ShowDialog() == true)
                await PollSnapshotAsync(forceReloadLists: true);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        Reconnect.IsEnabled = false;
        try
        {
            var host = new HostClient(App.Options);
            await host.EnsureStartedAsync(lifetime);
            await host.CallAsync("RegisterGui", lifetime);
            ShowNotice(null);
        }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested)
                ShowNotice(UiText.Get("RequestFailed") + "\n" + ex.Message);
        }
        finally
        {
            if (!lifetime.IsCancellationRequested) Reconnect.IsEnabled = true;
        }
        await PollSnapshotAsync(forceReloadLists: true);
    }
}
