using LiveSplit.Localization;
using LiveSplit.Model;
using LiveSplit.Model.RunImporters;
using LiveSplit.Options;
using LiveSplit.TimeFormatters;
using LiveSplit.UI;
using LiveSplit.Utils;
using LiveSplit.Web;
using LiveSplit.Web.Share;
using LiveSplit.Web.SRL;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;

namespace LiveSplit.View;

public partial class RunEditorDialog : Form
{
    private static string T(string source) => UiLocalizer.Translate(source, LanguageResolver.ResolveCurrentCultureLanguage());

    private const int ICONINDEX = 0;
    private const int SEGMENTNAMEINDEX = 1;
    private const int SPLITTIMEINDEX = 2;
    private const int SEGMENTTIMEINDEX = 3;
    private const int BESTSEGMENTINDEX = 4;
    private const int CUSTOMCOMPARISONSINDEX = 5;

    private const int HISTORY_SPLITTIMEINDEX = 2;
    private const int HISTORY_SEGMENTTIMEINDEX = 3;
    private const int HISTORY_SEGMENTBESTDIFFINDEX = 4;

    private const int MAXADDITIONSPERADDRANGE = 1000;

    public IRun Run { get; set; }
    public LiveSplitState CurrentState { get; set; }
    protected BindingList<ISegment> SegmentList { get; set; }
    protected ITimeFormatter TimeFormatter { get; set; }
    protected IList<TimeSpan?> SegmentTimeList { get; set; }
    protected bool IsInitialized = false;
    private Task _autoSplitterActivation;
    private bool updatingAutoSplitter;
    protected Time PreviousPersonalBestTime;
    private readonly CancellationTokenSource FillCbxGameTaskToken = new();

    private int? SelectedAttemptIndex = null;
    private IList<TimeSpan?> _cachedSegTimes = null;
    private IList<TimeSpan?> _cachedSplitTimes = null;
    private IList<TimeSpan?> _cachedSegmentBestDiffs = null;
    private int _cacheAttemptIndex = -1;
    private TimingMethod _cacheMethod;

    private const int HistoryPageSize = 50;
    private int currentPage = 1;
    private int totalPages = 1;
    private IList<Attempt> _filteredAttempts = [];

    protected bool IsGridTab => tabControl.SelectedTab == RealTime || tabControl.SelectedTab == GameTime;
    protected bool IsMetadataTab => tabControl.SelectedTab == Metadata;
    protected bool IsHistoryMode => pnlHistory.Visible;

    public List<Image> ImagesToDispose { get; set; }

    protected TimingMethod SelectedMethod
    {
        get => tabControl.SelectedTab == RealTime ? TimingMethod.RealTime : TimingMethod.GameTime;
        set => tabControl.SelectTab(value == TimingMethod.RealTime ? RealTime : GameTime);
    }

    public int CurrentSplitIndexOffset { get; set; }

    public bool AllowChangingSegments { get; set; }

    public event EventHandler RunEdited;
    public event EventHandler ComparisonRenamed;
    public event EventHandler SegmentRemovedOrAdded;

    private Control eCtl;

    private string[] gameNames;
    private IEnumerable<IGrouping<string, string>> abbreviations;

    public Image GameIcon { get => Run.GameIcon ?? Properties.Resources.DefaultGameIcon; set => Run.GameIcon = value; }
    public string GameName
    {
        get => Run.GameName;
        set
        {
            if (Run.GameName != value)
            {
                Run.GameName = value;
                if (IsMetadataTab)
                {
                    metadataControl.RefreshInformation();
                }

                RefreshCategoryAutoCompleteList();
                RaiseRunEdited();
                Run.Metadata.RunID = null;
            }
        }
    }
    public string CategoryName
    {
        get => Run.CategoryName;
        set
        {
            if (Run.CategoryName != value)
            {
                Run.CategoryName = value;
                if (IsMetadataTab)
                {
                    metadataControl.RefreshInformation();
                }

                RaiseRunEdited();
                Run.Metadata.RunID = null;
            }
        }
    }
    public string Offset
    {
        get => TimeFormatter.Format(Run.Offset);
        set
        {
            if (Regex.IsMatch(value, "[^0-9:.\\-−]"))
            {
                return;
            }

            try
            {
                Run.Offset = TimeSpanParser.Parse(value);
                Run.HasChanged = true;
            }
            catch { }
        }
    }
    public int AttemptCount
    {
        get => Run.AttemptCount;
        set
        {
            Run.AttemptCount = Math.Max(0, value);
            RaiseRunEdited();
        }
    }

    private class ParsingResults
    {
        public bool Parsed { get; set; }
        public object Value { get; set; }

        public ParsingResults(bool parsed, object value)
        {
            Parsed = parsed;
            Value = value;
        }
    }

    private class AttemptComboItem
    {
        public Attempt Attempt { get; }
        private readonly string displayText;

        public AttemptComboItem(Attempt attempt, string displayText)
        {
            Attempt = attempt;
            this.displayText = displayText;
        }

        public override string ToString() => displayText;
    }

    private class MonthFilterItem
    {
        public int Year { get; }
        public int Month { get; }

        public MonthFilterItem(int year, int month)
        {
            Year = year;
            Month = month;
        }

        public override string ToString() => $"{Year}/{Month:D2}";
    }

    public RunEditorDialog(LiveSplitState state)
    {
        InitializeComponent();
        CurrentState = state;
        Run = state.Run;
        Run.PropertyChanged += Run_PropertyChanged;
        PreviousPersonalBestTime = Run[^1].PersonalBestSplitTime;
        metadataControl.Metadata = Run.Metadata;
        metadataControl.MetadataChanged += metadataControl_MetadataChanged;
        CurrentSplitIndexOffset = 0;
        AllowChangingSegments = false;
        ImagesToDispose = [];
        SegmentTimeList = [];
        TimeFormatter = new ShortTimeFormatterMilliseconds();
        SegmentList = new BindingList<ISegment>(Run)
        {
            AllowNew = true,
            AllowRemove = true,
            AllowEdit = true
        };
        SegmentList.ListChanged += SegmentList_ListChanged;
        runGrid.AutoGenerateColumns = false;
        runGrid.AutoSize = true;
        runGrid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        runGrid.DataSource = SegmentList;
        runGrid.CellDoubleClick += runGrid_CellDoubleClick;
        runGrid.CellFormatting += runGrid_CellFormatting;
        runGrid.CellParsing += runGrid_CellParsing;
        runGrid.CellValidating += runGrid_CellValidating;
        runGrid.CellEndEdit += runGrid_CellEndEdit;
        runGrid.SelectionChanged += runGrid_SelectionChanged;
        runGrid.DataError += runGrid_DataError;

        var iconColumn = new DataGridViewImageColumn
        {
            ImageLayout = DataGridViewImageCellLayout.Zoom,
            Name = "Icon",
            Width = 50,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None
        };
        iconColumn.DefaultCellStyle.NullValue = new Bitmap(1, 1);
        runGrid.Columns.Add(iconColumn);

        var column = new DataGridViewTextBoxColumn
        {
            Name = "Segment Name",
            HeaderText = "Segment Name",
            MinimumWidth = 120,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        runGrid.Columns.Add(column);

        column = new DataGridViewTextBoxColumn
        {
            Name = "Split Time",
            HeaderText = "Split Time",
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None
        };
        column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        column.SortMode = DataGridViewColumnSortMode.NotSortable;
        runGrid.Columns.Add(column);

        column = new DataGridViewTextBoxColumn
        {
            Name = "Segment Time",
            HeaderText = "Segment Time",
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None
        };
        column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        column.SortMode = DataGridViewColumnSortMode.NotSortable;
        runGrid.Columns.Add(column);

        column = new DataGridViewTextBoxColumn
        {
            Name = "Best Segment",
            HeaderText = "Best Segment",
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None
        };
        column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        column.SortMode = DataGridViewColumnSortMode.NotSortable;
        runGrid.Columns.Add(column);

        runGrid.EditingControlShowing += runGrid_EditingControlShowing;

        cbxGameName.DataBindings.Add("Text", this, "GameName");
        cbxRunCategory.DataBindings.Add("Text", this, "CategoryName");
        tbxTimeOffset.DataBindings.Add("Text", this, "Offset");
        tbxAttempts.DataBindings.Add("Text", this, "AttemptCount");

        picGameIcon.Image = GameIcon;
        removeIconToolStripMenuItem.Enabled = state.Run.GameIcon != null;

        cbxGameName.GetAllItemsForText = x => [];

        cbxRunCategory.AutoCompleteSource = AutoCompleteSource.ListItems;
        cbxRunCategory.Items.AddRange(["Any%", "Low%", "100%"]);
        cbxRunCategory.AutoCompleteMode = AutoCompleteMode.SuggestAppend;

        SelectedMethod = state.CurrentTimingMethod;

        RefreshCategoryAutoCompleteList();
        UpdateSegmentList();
        RefreshAutoSplittingUI();
        SetClickEvents(this);

        cbxAttemptSelect.SelectedIndexChanged += cbxAttemptSelect_SelectedIndexChanged;
        btnPrevPage.Click += btnPrevPage_Click;
        btnNextPage.Click += btnNextPage_Click;
        chkCompletedOnly.CheckedChanged += chkCompletedOnly_CheckedChanged;
        chkPbSegmentsOnly.CheckedChanged += chkPbSegmentsOnly_CheckedChanged;
        cbxMonthFilter.SelectedIndexChanged += cbxMonthFilter_SelectedIndexChanged;
        btnDeleteAttempt.Click += btnDeleteAttempt_Click;

        UiLocalizer.Apply(this, LanguageResolver.ResolveCurrentCultureLanguage());
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        this.MoveIntoOwnerScreen();
    }

    private string[] SearchForGameName(string name)
    {
        name = name.ToLowerInvariant();
        return [.. abbreviations
            .Where(x => x.Key.ToLowerInvariant().Contains(name))
            .OrderBy(x => x.Key.ToLowerInvariant().Similarity(name))
            .SelectMany(x => x)
            .Distinct()
            .Take(10)];
    }

    private void Run_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "GameName")
        {
            cbxGameName.Text = Run.GameName;
        }
        else if (e.PropertyName == "CategoryName")
        {
            cbxRunCategory.Text = Run.CategoryName;
        }
    }

    private void metadataControl_MetadataChanged(object sender, EventArgs e)
    {
        var args = (MetadataChangedEventArgs)e;
        if (args.ClearRunID)
        {
            Run.Metadata.RunID = null;
            metadataControl.RefreshAssociateButton();
        }

        RaiseRunEdited();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AutoSplitterFactory.Instance.AutoSplittersChanged += AutoSplittersChanged;
        AutoSplittersChanged(this, EventArgs.Empty);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        AutoSplitterFactory.Instance.AutoSplittersChanged -= AutoSplittersChanged;
        if (_autoSplitterActivation is { IsCompleted: false } && Run?.AutoSplitter?.IsActivated == false)
        {
            DeactivateAutoSplitter();
        }
        base.OnHandleDestroyed(e);
    }

    private void AutoSplittersChanged(object sender, EventArgs e)
    {
        if (!IsHandleCreated || IsDisposed || Disposing)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() => RefreshAutoSplitter()));
        }
        catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed || Disposing)
        {
            // The window closed while the background update was being delivered.
        }
    }

    private async void RefreshAutoSplitter()
    {
        if (IsDisposed || Disposing || updatingAutoSplitter || Run == null || CurrentState.Run != Run)
        {
            return;
        }

        try
        {
            string game = IsInitialized ? cbxGameName.Text : Run.GameName;
            AutoSplitter previous = Run.AutoSplitter;
            if (AutoSplitterFactory.Instance.Reconcile(Run, game) != previous)
            {
                _autoSplitterActivation = null;
            }
            RefreshAutoSplittingUI();
            if (Run.AutoSplitter != null && game == Run.GameName)
            {
                if (_autoSplitterActivation == null || _autoSplitterActivation.IsCompleted)
                {
                    _autoSplitterActivation = Run.AutoSplitter.ActivateAsync(CurrentState);
                }
                RefreshAutoSplittingUI();
                await _autoSplitterActivation;
            }

            if (!IsDisposed && !Disposing && CurrentState.Run == Run)
            {
                RefreshAutoSplittingUI();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private void cbxGameName_TextChanged(object sender, EventArgs e)
    {
        if (IsInitialized)
        {
            Run.AutoSplitter?.DetachFromRun();
            _autoSplitterActivation = null;
            Run.AutoSplitter = AutoSplitterFactory.Instance.Create(cbxGameName.Text);
            RefreshAutoSplitter();
        }
    }

    private void DeactivateAutoSplitter()
    {
        Run.AutoSplitter?.Deactivate();
        _autoSplitterActivation = null;
    }

    private void FillCbxGameName()
    {
        var token = FillCbxGameTaskToken.Token;
        Task.Factory.StartNew(() =>
        {
            try
            {
                IEnumerable<string> cachedGameNames = CompositeGameList.Instance.GetGameNames(true);
                if (cachedGameNames != null)
                {
                    gameNames = [.. cachedGameNames];
                    AddCbxGameNamesIncremental(gameNames, token);
                }
                else
                {
                    cachedGameNames = new string[0];
                }

                IEnumerable<string> fetchedGameNames = CompositeGameList.Instance.GetGameNames(false);
                if (fetchedGameNames != null)
                {
                    gameNames = [.. fetchedGameNames];
                    string[] newGameNames = [.. gameNames.Except(cachedGameNames)];

                    abbreviations = gameNames
                    .Select(x => x.GetAbbreviations()
                        .Select(y => new KeyValuePair<string, string>(x, y)))
                    .SelectMany(x => x)
                    .GroupBy(x => x.Value, x => x.Key);
                    cbxGameName.GetAllItemsForText = x => SearchForGameName(x);

                    AddCbxGameNamesIncremental(newGameNames, token);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        }, token);
    }

    private void AddCbxGameNamesIncremental(string[] gamesToAdd, CancellationToken token)
    {
        if (gamesToAdd.Length > 0)
        {
            this.InvokeIfRequired(() =>
            {
                try
                {
                    int currentIdx = 0;
                    int count;
                    while (currentIdx < gamesToAdd.Count() && !token.IsCancellationRequested)
                    {
                        Application.DoEvents();
                        count = Math.Min(gamesToAdd.Count() - currentIdx, MAXADDITIONSPERADDRANGE);
                        string[] partialGamesToAdd = new string[count];
                        for (int i = 0; i < count; ++i)
                        {
                            partialGamesToAdd[i] = gamesToAdd[currentIdx + i];
                        }

                        cbxGameName.Items.AddRange(partialGamesToAdd);
                        currentIdx += count;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }
            });
        }
    }

    private void RefreshCategoryAutoCompleteList()
    {
        Task.Factory.StartNew(() =>
        {
            try
            {
                string[] categoryNames = ["Any%", "Low%", "100%"];
                try
                {
                    SpeedrunComSharp.Game game = Run.Metadata.Game;
                    if (game != null)
                    {
                        categoryNames = [.. game.FullGameCategories.Select(x => x.Name)];
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                }

                this.InvokeIfRequired(() =>
                {
                    try
                    {
                        cbxRunCategory.Items.Clear();
                        cbxRunCategory.Items.AddRange(categoryNames);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        });
    }

    private void runGrid_SelectionChanged(object sender, EventArgs e)
    {
        UpdateButtonsStatus();
    }

    private void SegmentList_ListChanged(object sender, ListChangedEventArgs e)
    {
        TimesModified();
        UpdateButtonsStatus();
    }

    private void UpdateButtonsStatus()
    {
        bool canModifySegments = AllowChangingSegments && !IsHistoryMode;

        btnAdd.Enabled = canModifySegments;
        btnInsert.Enabled = canModifySegments;
        btnOther.Enabled = canModifySegments;
        btnAddComparison.Enabled = canModifySegments;
        btnImportComparison.Enabled = canModifySegments;

        if (!canModifySegments)
        {
            btnRemove.Enabled = false;
            btnMoveDown.Enabled = false;
            btnMoveUp.Enabled = false;
        }
        else
        {
            btnRemove.Enabled = SegmentList.Count > 1;
            List<DataGridViewCell> selectedCells = [.. runGrid.SelectedCells.Cast<DataGridViewCell>().OrderBy(o => o.RowIndex)];

            if (selectedCells.Count > 0)
            {
                btnMoveUp.Enabled = selectedCells[0].RowIndex > 0;
                btnMoveDown.Enabled = selectedCells[^1].RowIndex < SegmentList.Count - 1;
            }
            else
            {
                btnMoveUp.Enabled = false;
                btnMoveDown.Enabled = false;
            }
        }
    }

    private void runGrid_EditingControlShowing(object sender, DataGridViewEditingControlShowingEventArgs e)
    {
        eCtl = e.Control;
        eCtl.TextChanged -= new EventHandler(eCtl_TextChanged);
        eCtl.KeyPress -= new KeyPressEventHandler(eCtl_KeyPress);
        eCtl.TextChanged += new EventHandler(eCtl_TextChanged);
        eCtl.KeyPress += new KeyPressEventHandler(eCtl_KeyPress);
    }

    private void eCtl_TextChanged(object sender, EventArgs e)
    {
        if (runGrid.CurrentCell.ColumnIndex is SPLITTIMEINDEX or BESTSEGMENTINDEX or SEGMENTTIMEINDEX or >= CUSTOMCOMPARISONSINDEX)
        {
            if (Regex.IsMatch(eCtl.Text, "[^0-9:.]"))
            {
                eCtl.Text = Regex.Replace(eCtl.Text, "[^0-9:.]", "");
            }
        }
    }

    private void eCtl_KeyPress(object sender, KeyPressEventArgs e)
    {
        if (runGrid.CurrentCell.ColumnIndex is SPLITTIMEINDEX or BESTSEGMENTINDEX or SEGMENTTIMEINDEX or >= CUSTOMCOMPARISONSINDEX)
        {
            if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar) && e.KeyChar != ':' && e.KeyChar != '.' && e.KeyChar != ',')
            {
                e.Handled = true;
            }
        }
    }

    private void runGrid_CellEndEdit(object sender, DataGridViewCellEventArgs e)
    {
        runGrid.Rows[e.RowIndex].ErrorText = "";
    }

    private void runGrid_CellValidating(object sender, DataGridViewCellValidatingEventArgs e)
    {
        if (e.ColumnIndex is SPLITTIMEINDEX or BESTSEGMENTINDEX or SEGMENTTIMEINDEX or >= CUSTOMCOMPARISONSINDEX)
        {
            if (string.IsNullOrWhiteSpace(e.FormattedValue.ToString()))
            {
                return;
            }

            try
            {
                TimeSpanParser.Parse(e.FormattedValue.ToString());
            }
            catch
            {
                e.Cancel = true;
                runGrid.Rows[e.RowIndex].ErrorText = "Invalid Time";
            }
        }
    }

    private void runGrid_CellParsing(object sender, DataGridViewCellParsingEventArgs e)
    {
        if (SelectedAttemptIndex != null)
        {
            ParseHistoryCell(e.Value, e.RowIndex, e.ColumnIndex, e);
            return;
        }

        ParsingResults parsingResults = ParseCell(e.Value, e.RowIndex, e.ColumnIndex, true);
        if (parsingResults.Parsed)
        {
            e.ParsingApplied = true;
            e.Value = parsingResults.Value;
        }
        else
        {
            e.ParsingApplied = false;
        }
    }

    private void ParseHistoryCell(object value, int rowIndex, int columnIndex, DataGridViewCellParsingEventArgs e)
    {
        if (columnIndex == HISTORY_SEGMENTBESTDIFFINDEX)
        {
            e.ParsingApplied = false;
            return;
        }

        if (columnIndex == SEGMENTNAMEINDEX)
        {
            e.ParsingApplied = false;
            return;
        }

        if (columnIndex is not HISTORY_SPLITTIMEINDEX and not HISTORY_SEGMENTTIMEINDEX)
        {
            e.ParsingApplied = false;
            return;
        }

        int attemptIndex = SelectedAttemptIndex.Value;
        TimingMethod method = SelectedMethod;
        ISegment segment = Run[rowIndex];

        if (string.IsNullOrWhiteSpace(value?.ToString()))
        {
            if (segment.SegmentHistory.ContainsKey(attemptIndex))
            {
                var time = segment.SegmentHistory[attemptIndex];
                time[method] = null;
                segment.SegmentHistory[attemptIndex] = time;
            }

            e.Value = null;
            e.ParsingApplied = true;
            AfterHistoryEdit();
            return;
        }

        TimeSpan newSegmentTime;
        TimeSpan newSplitTime = TimeSpan.Zero; // Only meaningful when editing the Split Time column

        try
        {
            var parsed = TimeSpanParser.Parse(value.ToString());

            if (columnIndex == HISTORY_SEGMENTTIMEINDEX)
            {
                newSegmentTime = parsed;
            }
            else
            {
                IList<TimeSpan?> splitTimes = HistoryTimeCalculator.GetSplitTimesForAttempt(Run, attemptIndex, method);
                TimeSpan? prevSplitTime = (rowIndex > 0 ? splitTimes[rowIndex - 1] : TimeSpan.Zero) ?? TimeSpan.Zero;
                newSplitTime = parsed;
                if (newSplitTime < prevSplitTime.Value)
                    newSplitTime = prevSplitTime.Value;

                newSegmentTime = newSplitTime - prevSplitTime.Value;
            }
        }
        catch
        {
            e.ParsingApplied = false;
            return;
        }

        if (segment.SegmentHistory.TryGetValue(attemptIndex, out Time existing))
        {
            existing[method] = newSegmentTime;
            segment.SegmentHistory[attemptIndex] = existing;
        }
        else
        {
            var time = new Time();
            time[method] = newSegmentTime;
            segment.SegmentHistory[attemptIndex] = time;
        }

        // Store a TimeSpan matching the column's semantic value (split vs segment time).
        // This mirrors normal mode (ParseCell returns TimeSpan) and keeps the cell's
        // underlying value consistent with the column. CellFormatting will reformat
        // for display via the cache after AfterHistoryEdit invalidates the columns.
        e.Value = columnIndex == HISTORY_SPLITTIMEINDEX ? newSplitTime : newSegmentTime;
        e.ParsingApplied = true;
        AfterHistoryEdit();
    }

    private ParsingResults ParseCell(object value, int rowIndex, int columnIndex, bool shouldFix)
    {
        if (columnIndex == SEGMENTNAMEINDEX)
        {
            Run[rowIndex].Name = value.ToString();
            RaiseRunEdited();
            return new ParsingResults(true, value);
        }

        if (string.IsNullOrWhiteSpace(value.ToString()))
        {
            value = null;
            if (columnIndex == SPLITTIMEINDEX)
            {
                var time = new Time(Run[rowIndex].PersonalBestSplitTime);
                time[SelectedMethod] = null;
                Run[rowIndex].PersonalBestSplitTime = time;
            }

            if (columnIndex == BESTSEGMENTINDEX)
            {
                var time = new Time(Run[rowIndex].BestSegmentTime);
                time[SelectedMethod] = null;
                Run[rowIndex].BestSegmentTime = time;
            }

            if (columnIndex == SEGMENTTIMEINDEX)
            {
                SegmentTimeList[rowIndex] = null;
                if (shouldFix)
                {
                    FixSplitsFromSegments();
                }
            }

            if (columnIndex >= CUSTOMCOMPARISONSINDEX)
            {
                var time = new Time(Run[rowIndex].Comparisons[runGrid.Columns[columnIndex].Name]);
                time[SelectedMethod] = null;
                Run[rowIndex].Comparisons[runGrid.Columns[columnIndex].Name] = time;
            }

            if (shouldFix)
            {
                Fix();
            }

            TimesModified();
            return new ParsingResults(true, value);
        }

        try
        {
            value = TimeSpanParser.Parse(value.ToString());
            if (columnIndex == SEGMENTTIMEINDEX)
            {
                SegmentTimeList[rowIndex] = (TimeSpan)value;
                if (shouldFix)
                {
                    FixSplitsFromSegments();
                }
            }

            if (columnIndex >= CUSTOMCOMPARISONSINDEX)
            {
                var time = new Time(Run[rowIndex].Comparisons[runGrid.Columns[columnIndex].Name]);
                time[SelectedMethod] = (TimeSpan)value;
                Run[rowIndex].Comparisons[runGrid.Columns[columnIndex].Name] = time;
            }

            if (columnIndex == SPLITTIMEINDEX)
            {
                var time = new Time(Run[rowIndex].PersonalBestSplitTime);
                time[SelectedMethod] = (TimeSpan)value;
                Run[rowIndex].PersonalBestSplitTime = time;
            }

            if (columnIndex == BESTSEGMENTINDEX)
            {
                var time = new Time(Run[rowIndex].BestSegmentTime);
                time[SelectedMethod] = (TimeSpan)value;
                Run[rowIndex].BestSegmentTime = time;
            }

            if (shouldFix)
            {
                Fix();
            }

            TimesModified();
            return new ParsingResults(true, value);
        }
        catch { }

        return new ParsingResults(false, null);
    }

    private void InvalidateHistoryCache()
    {
        _cacheAttemptIndex = -1;
        _cachedSegTimes = null;
        _cachedSplitTimes = null;
        _cachedSegmentBestDiffs = null;
    }

    private void AfterHistoryEdit()
    {
        InvalidateHistoryCache();
        Run.FixSplits();
        RaiseRunEdited();
        runGrid.InvalidateColumn(HISTORY_SPLITTIMEINDEX);
        runGrid.InvalidateColumn(HISTORY_SEGMENTTIMEINDEX);
        runGrid.InvalidateColumn(HISTORY_SEGMENTBESTDIFFINDEX);
    }

    private void EnsureHistoryCache()
    {
        if (_cacheAttemptIndex == SelectedAttemptIndex.Value && _cacheMethod == SelectedMethod)
            return;
        _cacheAttemptIndex = SelectedAttemptIndex.Value;
        _cacheMethod = SelectedMethod;
        _cachedSegTimes = HistoryTimeCalculator.GetSegmentTimesForAttempt(Run, _cacheAttemptIndex, _cacheMethod);
        _cachedSplitTimes = HistoryTimeCalculator.GetSplitTimesForAttempt(Run, _cacheAttemptIndex, _cacheMethod);
        _cachedSegmentBestDiffs = HistoryTimeCalculator.GetSegmentBestDiffsForAttempt(Run, _cacheAttemptIndex, _cacheMethod);
    }

    private void SwitchToHistoryMode(int attemptIndex)
    {
        InvalidateHistoryCache();

        // Remove columns beyond Segment Name (keep Icon=0, SegmentName=1)
        while (runGrid.Columns.Count > 2)
            runGrid.Columns.RemoveAt(2);

        // Add Split Time column
        var splitCol = new DataGridViewTextBoxColumn
        {
            Name = "Split Time",
            HeaderText = T("Split Time"),
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        splitCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(splitCol);

        // Add Segment Time column
        var segCol = new DataGridViewTextBoxColumn
        {
            Name = "Segment Time",
            HeaderText = T("Segment Time"),
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        segCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(segCol);

        // Add Best Segment Diff column (read-only)
        var diffCol = new DataGridViewTextBoxColumn
        {
            Name = "Best Segment Diff",
            HeaderText = T("Best Segment Diff"),
            Width = 120,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        diffCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(diffCol);

        // Make Segment Name read-only in history mode
        runGrid.Columns[SEGMENTNAMEINDEX].ReadOnly = true;

        // Set history mode AFTER columns are fully configured
        // (prevents intermediate repaints from using history formatter with wrong column state)
        SelectedAttemptIndex = attemptIndex;
        InvalidateHistoryCache();
        runGrid.Invalidate();
    }

    private void SwitchToNormalMode()
    {
        SelectedAttemptIndex = null;
        InvalidateHistoryCache();

        // Remove all columns after Icon
        while (runGrid.Columns.Count > 1)
            runGrid.Columns.RemoveAt(1);

        // Restore normal columns (matching constructor column setup)
        var segNameCol = new DataGridViewTextBoxColumn
        {
            Name = "Segment Name",
            HeaderText = T("Segment Name"),
            MinimumWidth = 120,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        runGrid.Columns.Add(segNameCol);

        var splitCol = new DataGridViewTextBoxColumn
        {
            Name = "Split Time",
            HeaderText = T("Split Time"),
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        splitCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(splitCol);

        var segCol = new DataGridViewTextBoxColumn
        {
            Name = "Segment Time",
            HeaderText = T("Segment Time"),
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        segCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(segCol);

        var bestCol = new DataGridViewTextBoxColumn
        {
            Name = "Best Segment",
            HeaderText = T("Best Segment"),
            Width = 100,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
        bestCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        runGrid.Columns.Add(bestCol);

        // Restore segment name column editability
        runGrid.Columns[SEGMENTNAMEINDEX].ReadOnly = false;

        // Re-add custom comparison columns (from Run.CustomComparisons)
        foreach (string comparison in Run.CustomComparisons)
        {
            if (comparison == Model.Run.PersonalBestComparisonName)
                continue;
            var customCol = new DataGridViewTextBoxColumn
            {
                Name = comparison,
                HeaderText = comparison,
                Width = 100,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            customCol.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            runGrid.Columns.Add(customCol);
        }

        runGrid.Invalidate();
    }

    private void RefreshHistoryList()
    {
        var method = SelectedMethod;
        DateTime? fromDate = null;
        DateTime? toDate = null;
        if (cbxMonthFilter.SelectedItem is MonthFilterItem selectedMonth)
        {
            fromDate = new DateTime(selectedMonth.Year, selectedMonth.Month, 1);
            toDate = fromDate.Value.AddMonths(1).AddTicks(-1);
        }

        var filter = new RunHistoryFilter(
            CompletedOnly: chkCompletedOnly.Checked,
            PbSegmentsOnly: chkPbSegmentsOnly.Checked,
            FromDate: fromDate,
            ToDate: toDate,
            Method: method
        );
        _filteredAttempts = RunHistoryService.GetFilteredAttempts(Run, filter);

        totalPages = _filteredAttempts.Count == 0 ? 1 : (_filteredAttempts.Count + HistoryPageSize - 1) / HistoryPageSize;
        if (currentPage > totalPages)
            currentPage = totalPages;
        if (currentPage < 1)
            currentPage = 1;

        var pageAttempts = RunHistoryService.GetPage(_filteredAttempts, currentPage, HistoryPageSize);

        cbxAttemptSelect.Items.Clear();
        foreach (var attempt in pageAttempts)
        {
            string timeStr = attempt.Time[method] != null ? TimeFormatter.Format(attempt.Time[method].Value) : "—";
            string dateStr = attempt.Started.HasValue ? attempt.Started.Value.Time.ToString("yyyy/MM/dd") : "—";
            cbxAttemptSelect.Items.Add(new AttemptComboItem(attempt, $"#{attempt.Index} — {timeStr} — {dateStr}"));
        }

        lblPageInfo.Text = string.Format(T("Page {0} / {1}"), currentPage, totalPages);
        btnPrevPage.Enabled = currentPage > 1;
        btnNextPage.Enabled = currentPage < totalPages;

        if (cbxAttemptSelect.Items.Count > 0)
        {
            cbxAttemptSelect.SelectedIndex = 0;
            // SwitchToHistoryMode will be called by cbxAttemptSelect.SelectedIndexChanged
        }
        else
        {
            cbxAttemptSelect.Text = T("No matching attempts");
            btnDeleteAttempt.Enabled = false;
        }
    }

    private void cbxAttemptSelect_SelectedIndexChanged(object sender, EventArgs e)
    {
        if (cbxAttemptSelect.SelectedItem is AttemptComboItem item)
        {
            SwitchToHistoryMode(item.Attempt.Index);
            btnDeleteAttempt.Enabled = true;
        }
        else
        {
            btnDeleteAttempt.Enabled = false;
        }
    }

    private void btnPrevPage_Click(object sender, EventArgs e)
    {
        if (currentPage > 1)
        {
            currentPage--;
            RefreshHistoryList();
        }
    }

    private void btnNextPage_Click(object sender, EventArgs e)
    {
        if (currentPage < totalPages)
        {
            currentPage++;
            RefreshHistoryList();
        }
    }

    private void chkCompletedOnly_CheckedChanged(object sender, EventArgs e)
    {
        currentPage = 1;
        RefreshHistoryList();
    }

    private void chkPbSegmentsOnly_CheckedChanged(object sender, EventArgs e)
    {
        currentPage = 1;
        RefreshHistoryList();
    }

    private void cbxMonthFilter_SelectedIndexChanged(object sender, EventArgs e)
    {
        currentPage = 1;
        RefreshHistoryList();
    }

    private void PopulateMonthFilter()
    {
        cbxMonthFilter.SelectedIndexChanged -= cbxMonthFilter_SelectedIndexChanged;

        cbxMonthFilter.Items.Clear();
        cbxMonthFilter.Items.Add("All");

        var months = Run.AttemptHistory
            .Where(a => a.Started.HasValue)
            .Select(a => new { a.Started.Value.Time.Year, a.Started.Value.Time.Month })
            .Distinct()
            .OrderByDescending(m => m.Year)
            .ThenByDescending(m => m.Month)
            .ToList();

        foreach (var m in months)
            cbxMonthFilter.Items.Add(new MonthFilterItem(m.Year, m.Month));

        bool restored = false;
        if (cbxMonthFilter.SelectedItem is MonthFilterItem previousMonth)
        {
            foreach (object item in cbxMonthFilter.Items)
            {
                if (item is MonthFilterItem mfi && mfi.Year == previousMonth.Year && mfi.Month == previousMonth.Month)
                {
                    cbxMonthFilter.SelectedItem = item;
                    restored = true;
                    break;
                }
            }
        }

        if (!restored)
            cbxMonthFilter.SelectedIndex = 0;

        cbxMonthFilter.SelectedIndexChanged += cbxMonthFilter_SelectedIndexChanged;
    }

    private void runGrid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < Run.Count)
        {
            if (SelectedAttemptIndex != null)
            {
                // History mode formatting
                if (e.ColumnIndex == ICONINDEX)
                {
                    e.Value = Run[e.RowIndex].Icon;
                    return;
                }

                if (e.ColumnIndex == SEGMENTNAMEINDEX)
                {
                    e.Value = Run[e.RowIndex].Name;
                    e.FormattingApplied = true;
                    return;
                }

                if (e.ColumnIndex is HISTORY_SPLITTIMEINDEX or HISTORY_SEGMENTTIMEINDEX or HISTORY_SEGMENTBESTDIFFINDEX)
                {
                    EnsureHistoryCache();
                    TimeSpan? value = null;
                    if (e.ColumnIndex == HISTORY_SPLITTIMEINDEX && _cachedSplitTimes != null)
                        value = _cachedSplitTimes[e.RowIndex];
                    else if (e.ColumnIndex == HISTORY_SEGMENTTIMEINDEX && _cachedSegTimes != null)
                        value = _cachedSegTimes[e.RowIndex];
                    else if (e.ColumnIndex == HISTORY_SEGMENTBESTDIFFINDEX && _cachedSegmentBestDiffs != null)
                        value = _cachedSegmentBestDiffs[e.RowIndex];

                    if (value == null)
                    {
                        e.Value = "";
                        e.FormattingApplied = true;
                    }
                    else if (e.ColumnIndex == HISTORY_SEGMENTBESTDIFFINDEX)
                    {
                        // Format Best Segment diff with sign
                        string sign = value.Value >= TimeSpan.Zero ? "+" : "-";
                        e.Value = sign + TimeFormatter.Format(value.Value.Duration());
                        // Color: positive = red (slower), negative = green (faster)
                        e.CellStyle.ForeColor = value.Value >= TimeSpan.Zero
                            ? Color.FromArgb(204, 52, 44)
                            : Color.FromArgb(26, 160, 64);
                        e.FormattingApplied = true;
                    }
                    else
                    {
                        e.Value = TimeFormatter.Format(value.Value);
                        e.FormattingApplied = true;
                    }

                    return;
                }

                return; // Other columns in history mode: show nothing
            }

            if (e.ColumnIndex == SPLITTIMEINDEX)
            {
                TimeSpan? comparisonValue = Run[e.RowIndex].PersonalBestSplitTime[SelectedMethod];
                if (comparisonValue == null)
                {
                    e.Value = "";
                    e.FormattingApplied = false;
                }
                else
                {
                    e.Value = TimeFormatter.Format(comparisonValue);
                    e.FormattingApplied = true;
                }
            }
            else if (e.ColumnIndex == BESTSEGMENTINDEX)
            {
                TimeSpan? comparisonValue = Run[e.RowIndex].BestSegmentTime[SelectedMethod];
                if (comparisonValue == null)
                {
                    e.Value = "";
                    e.FormattingApplied = false;
                }
                else
                {
                    e.Value = TimeFormatter.Format(comparisonValue);
                    e.FormattingApplied = true;
                }
            }
            else if (e.ColumnIndex >= CUSTOMCOMPARISONSINDEX)
            {
                TimeSpan? comparisonValue = Run[e.RowIndex].Comparisons[runGrid.Columns[e.ColumnIndex].Name][SelectedMethod];
                if (comparisonValue == null)
                {
                    e.Value = "";
                    e.FormattingApplied = false;
                }
                else
                {
                    e.Value = TimeFormatter.Format(comparisonValue);
                    e.FormattingApplied = true;
                }
            }
            else if (e.ColumnIndex == SEGMENTTIMEINDEX)
            {
                if (SegmentTimeList[e.RowIndex] == null)
                {
                    e.Value = "";
                    e.FormattingApplied = false;
                }
                else
                {
                    e.Value = TimeFormatter.Format(SegmentTimeList[e.RowIndex].Value);
                    e.FormattingApplied = true;
                }
            }
            else if (e.ColumnIndex == SEGMENTNAMEINDEX)
            {
                e.Value = Run[e.RowIndex].Name;
            }
            else if (e.ColumnIndex == ICONINDEX)
            {
                e.Value = Run[e.RowIndex].Icon;
            }
        }
    }

    private void runGrid_DataError(object sender, DataGridViewDataErrorEventArgs e)
    {
        // Avoid throwing into the WinForms message loop, but log so real bugs
        // (e.g. parsing/formatting issues introduced by future changes) are not
        // silently swallowed.
        if (e.Exception != null)
        {
            Log.Error(e.Exception);
        }
        else
        {
            Log.Error($"DataGridView data error at row {e.RowIndex}, column {e.ColumnIndex}, context {e.Context}.");
        }

        e.ThrowException = false;
    }

    private void runGrid_CellDoubleClick(object sender, DataGridViewCellEventArgs e)
    {
        if (e.ColumnIndex == ICONINDEX && e.RowIndex >= 0 && e.RowIndex < Run.Count)
        {
            var dialog = new OpenFileDialog
            {
                Filter = T("Image Files|*.BMP;*.JPG;*.GIF;*.JPEG;*.PNG|All files (*.*)|*.*")
            };
            bool multiEdit = runGrid.SelectedCells.Count > 1;
            dialog.Title = !string.IsNullOrEmpty(Run[e.RowIndex].Name) && !multiEdit
                ? string.Format(T("Set Icon for {0}..."), Run[e.RowIndex].Name)
                : T("Set Icon...");

            DialogResult result = dialog.ShowDialog();
            if (result == DialogResult.OK)
            {
                ChangeImage(e.RowIndex, dialog.FileName, multiEdit);
            }
        }
    }

    private void ChangeImage(int rowIndex, string fileName, bool multiEdit)
    {
        try
        {
            var image = Image.FromFile(fileName);

            if (!multiEdit)
            {
                var oldImage = (Image)runGrid.Rows[rowIndex].Cells[ICONINDEX].Value;
                if (oldImage != null)
                {
                    ImagesToDispose.Add(oldImage);
                }

                Run[rowIndex].Icon = image;
                runGrid.NotifyCurrentCellDirty(true);
            }
            else
            {
                foreach (DataGridViewCell cell in runGrid.SelectedCells)
                {
                    if (cell.ColumnIndex != ICONINDEX)
                    {
                        continue;
                    }

                    var oldImage = (Image)cell.Value;
                    if (oldImage != null)
                    {
                        ImagesToDispose.Add(oldImage);
                    }

                    Run[cell.RowIndex].Icon = (Image)image.Clone();
                    runGrid.UpdateCellValue(ICONINDEX, cell.RowIndex);
                }
            }

            RaiseRunEdited();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            MessageBox.Show(T("Could not load image!"), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Fix()
    {
        Run.FixSplits();
        UpdateSegmentList();
        runGrid.InvalidateColumn(SPLITTIMEINDEX);
        runGrid.InvalidateColumn(BESTSEGMENTINDEX);
        runGrid.InvalidateColumn(SEGMENTTIMEINDEX);
        for (int index = CUSTOMCOMPARISONSINDEX; index < runGrid.Columns.Count; index++)
        {
            runGrid.InvalidateColumn(index);
        }
    }

    private void SetGameIcon(Image icon)
    {
        ImagesToDispose.Add(GameIcon);
        GameIcon = icon;
        picGameIcon.Image = GameIcon;
        removeIconToolStripMenuItem.Enabled = GameIcon != null;
    }

    private void picGameIcon_DoubleClick(object sender, EventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = !string.IsNullOrEmpty(GameName) ? string.Format(T("Set Icon for {0}..."), GameName) : T("Set Game Icon..."),

            Filter = T("Image Files|*.BMP;*.JPG;*.GIF;*.JPEG;*.PNG|All files (*.*)|*.*")
        };
        DialogResult result = dialog.ShowDialog();
        if (result == DialogResult.OK)
        {
            try
            {
                var icon = Image.FromFile(dialog.FileName);
                SetGameIcon(icon);
                RaiseRunEdited();
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                MessageBox.Show(T("Could not load image!"), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private void btnBrowseLayout_Click(object sender, EventArgs e)
    {
        string initialPath = Path.GetDirectoryName(Run.LayoutPath);
        using var openFileDialog = new OpenFileDialog();
        initialPath ??= Path.GetDirectoryName(CurrentState.Layout.FilePath);

        if (initialPath != null)
        {
            openFileDialog.InitialDirectory = initialPath;
        }

        openFileDialog.Filter = T("LiveSplit Layout (*.lsl)|*.lsl|All files (*.*)|*.*");
        if (openFileDialog.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        if (SaveAndApplyLayoutPath(openFileDialog.FileName))
        {
            ApplyLayoutPathToCbx(openFileDialog.FileName);
        }
    }

    private void FillCbxLayoutToUseItems()
    {
        cbxLayoutToUse.Items.Add(Tuple.Create("Default Layout", "?default"));
        var range = CurrentState.Settings.RecentLayouts
            .Reverse()
            .Where(e => !string.IsNullOrEmpty(e))
            .Select(value =>
            {
                string key = Path.GetFileNameWithoutExtension(value).EscapeMenuItemText();
                return Tuple.Create(key, value);
            }).ToList();
        cbxLayoutToUse.Items.AddRange(range.ToArray());
    }

    private void ApplyLayoutPathToCbx(string layoutPath)
    {
        Tuple<string, string> selected = null;
        foreach (Tuple<string, string> item in cbxLayoutToUse.Items)
        {
            if (item.Item2 == layoutPath)
            {
                selected = item;
                break;
            }
        }

        if (selected == null)
        {
            string fileName = Path.GetFileNameWithoutExtension(layoutPath).EscapeMenuItemText();
            selected = Tuple.Create(fileName, layoutPath);
            cbxLayoutToUse.Items.Insert(1, selected);
        }

        cbxLayoutToUse.SelectedItem = selected;
    }

    private void InitializeUseLayoutUI()
    {
        cbxLayoutToUse.DisplayMember = "Item1";
        FillCbxLayoutToUseItems();
        if (string.IsNullOrEmpty(Run.LayoutPath))
        {
            chkbxUseLayout.Checked = false;
            flpnlLayoutSelect.Enabled = false;
            return;
        }

        ApplyLayoutPathToCbx(Run.LayoutPath);
        chkbxUseLayout.Checked = true;
    }

    private void SaveLayoutPath(string layoutPath)
    {
        Run.LayoutPath = layoutPath;
        RaiseRunEdited();
    }

    private bool SaveAndApplyLayoutPath(string layoutPath)
    {
        if (Run.LayoutPath == layoutPath)
        {
            return true;
        }

        TimerForm timerForm;
        try
        {
            timerForm = Application.OpenForms.OfType<TimerForm>().First();
        }
        catch (Exception e)
        {
            Log.Error(e);
            return false;
        }

        bool success = false;
        if (layoutPath == "?default")
        {
            timerForm.LoadDefaultLayout();
            success = true;
        }
        else
        {
            success = timerForm.OpenLayoutFromFile(layoutPath);
        }

        if (success)
        {
            SaveLayoutPath(layoutPath);
        }

        return success;
    }

    private void cbxLayoutToUse_SelectionChangeCommitted(object sender, EventArgs e)
    {
        if (cbxLayoutToUse.SelectedItem == null)
        {
            return;
        }

        string selected = ((Tuple<string, string>)cbxLayoutToUse.SelectedItem).Item2;
        if (string.IsNullOrEmpty(selected))
        {
            return;
        }

        SaveAndApplyLayoutPath(selected);
    }

    private void cbxLayoutToUse_DragDrop(object sender, DragEventArgs e)
    {
        string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop, false);
        foreach (string path in paths)
        {
            if (Path.GetExtension(path).ToLower() != ".lsl")
            {
                continue;
            }

            if (SaveAndApplyLayoutPath(path))
            {
                ApplyLayoutPathToCbx(path);
            }

            break;
        }
    }

    private void cbxLayoutToUse_DragEnter(object sender, DragEventArgs e)
    {
        e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void chkbxUseLayout_CheckedChanged(object sender, EventArgs e)
    {
        flpnlLayoutSelect.Enabled = chkbxUseLayout.Checked;
        string layoutPath = chkbxUseLayout.Checked && cbxLayoutToUse.SelectedItem != null ?
            ((Tuple<string, string>)cbxLayoutToUse.SelectedItem).Item2 : null;
        if (Run.LayoutPath == layoutPath)
        {
            return;
        }

        SaveLayoutPath(layoutPath);
    }

    private void btnOK_Click(object sender, EventArgs e)
    {
        DialogResult = DialogResult.OK;
        Close();
    }

    private void btnCancel_Click(object sender, EventArgs e)
    {
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private void UpdateSegmentList()
    {
        TimeSpan previousTime = TimeSpan.Zero;
        SegmentTimeList.Clear();
        foreach (ISegment curSeg in Run)
        {
            TimeSpan? splitTime = curSeg.PersonalBestSplitTime[SelectedMethod];

            SegmentTimeList.Add(splitTime - previousTime);

            if (splitTime != null)
            {
                previousTime = splitTime.Value;
            }
        }
    }

    private void FixSplitsFromSegments()
    {
        TimeSpan previousTime = TimeSpan.Zero;
        for (int index = 0; index < Run.Count; index++)
        {
            ISegment curSegment = Run[index];
            TimeSpan? curSegTime = SegmentTimeList[index];

            var time = new Time(curSegment.PersonalBestSplitTime);
            time[SelectedMethod] = previousTime + curSegTime;
            curSegment.PersonalBestSplitTime = time;

            if (curSegTime != null)
            {
                previousTime = curSegment.PersonalBestSplitTime[SelectedMethod].Value;
            }
        }
    }

    private void btnInsert_Click(object sender, EventArgs e)
    {
        var newSegment = new Segment("");
        Run.ImportBestSegment(runGrid.CurrentRow.Index);

        int maxIndex = Run.AttemptHistory.Select(x => x.Index).DefaultIfEmpty(0).Max();
        for (int x = Run.GetMinSegmentHistoryIndex(); x <= maxIndex; x++)
        {
            newSegment.SegmentHistory.Add(x, default);
        }

        SegmentList.Insert(runGrid.CurrentRow.Index, newSegment);
        runGrid.ClearSelection();
        runGrid.CurrentCell = runGrid.Rows[runGrid.CurrentRow.Index - 1].Cells[runGrid.CurrentCell.ColumnIndex];
        runGrid.CurrentCell.Selected = true;

        Fix();

        SegmentRemovedOrAdded(null, null);
    }

    private void btnAdd_Click(object sender, EventArgs e)
    {
        var newSegment = new Segment("");
        if (runGrid.CurrentRow.Index + 1 < Run.Count)
        {
            Run.ImportBestSegment(runGrid.CurrentRow.Index + 1);
        }

        int maxIndex = Run.AttemptHistory.Select(x => x.Index).DefaultIfEmpty(0).Max();
        for (int x = Run.GetMinSegmentHistoryIndex(); x <= maxIndex; x++)
        {
            newSegment.SegmentHistory.Add(x, default);
        }

        SegmentList.Insert(runGrid.CurrentRow.Index + 1, newSegment);
        runGrid.ClearSelection();
        runGrid.CurrentCell = runGrid.Rows[runGrid.CurrentRow.Index + 1].Cells[runGrid.CurrentCell.ColumnIndex];
        runGrid.CurrentCell.Selected = true;

        Fix();

        SegmentRemovedOrAdded(null, null);
    }

    private void runGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Delete)
        {
            foreach (DataGridViewCell selectedObject in runGrid.SelectedCells.OfType<DataGridViewCell>().Reverse())
            {
                DataGridViewCell selectedCell = selectedObject;

                if (selectedCell.RowIndex >= Run.Count || selectedCell.RowIndex < 0)
                {
                    continue;
                }

                if (selectedCell.ColumnIndex == SEGMENTNAMEINDEX)
                {
                    Run[selectedCell.RowIndex].Name = "";
                    RaiseRunEdited();
                }
                else if (selectedCell.ColumnIndex == ICONINDEX)
                {
                    if (Run[selectedCell.RowIndex].Icon != null)
                    {
                        ImagesToDispose.Add(Run[selectedCell.RowIndex].Icon);
                    }

                    Run[selectedCell.RowIndex].Icon = null;
                    RaiseRunEdited();
                }
                else
                {
                    if (selectedCell.ColumnIndex == SPLITTIMEINDEX)
                    {
                        var time = new Time(Run[selectedCell.RowIndex].PersonalBestSplitTime);
                        time[SelectedMethod] = null;
                        Run[selectedCell.RowIndex].PersonalBestSplitTime = time;
                    }
                    else if (selectedCell.ColumnIndex == SEGMENTTIMEINDEX)
                    {
                        SegmentTimeList[selectedCell.RowIndex] = null;
                        FixSplitsFromSegments();
                    }
                    else if (selectedCell.ColumnIndex == BESTSEGMENTINDEX)
                    {
                        var time = new Time(Run[selectedCell.RowIndex].BestSegmentTime);
                        time[SelectedMethod] = null;
                        Run[selectedCell.RowIndex].BestSegmentTime = time;
                    }
                    else if (selectedCell.ColumnIndex >= CUSTOMCOMPARISONSINDEX)
                    {
                        var time = new Time(Run[selectedCell.RowIndex].Comparisons[selectedCell.OwningColumn.Name]);
                        time[SelectedMethod] = null;
                        Run[selectedCell.RowIndex].Comparisons[selectedCell.OwningColumn.Name] = time;
                    }

                    Fix();
                    TimesModified();
                }
            }

            runGrid.Invalidate();
        }

        if (e.Control && e.KeyCode == Keys.V)
        {
            char[] rowSplitter = ['\n'];
            char[] columnSplitter = ['\t'];

            IDataObject dataInClipboard = Clipboard.GetDataObject();
            string stringInClipboard = (string)dataInClipboard.GetData(DataFormats.Text);

            if (stringInClipboard != null && runGrid.SelectedCells.Count > 0)
            {
                string[] rowsInClipboard = stringInClipboard.Replace("\r\n", "\n").Split(rowSplitter);

                int r = runGrid.SelectedCells[0].RowIndex;
                int c = runGrid.SelectedCells[0].ColumnIndex;

                int maxRow = Math.Min(rowsInClipboard.Length, runGrid.RowCount - r);

                bool splitsChanged = false;
                bool segmentsChanged = false;
                bool shouldFix = false;

                for (int iRow = r; iRow < r + maxRow; iRow++)
                {
                    string[] valuesInRow = rowsInClipboard[iRow - r].Split(columnSplitter);

                    for (int iCol = c; iCol < c + valuesInRow.Length; iCol++)
                    {
                        if (runGrid.ColumnCount - 1 >= iCol)
                        {
                            if (iCol == SEGMENTTIMEINDEX)
                            {
                                segmentsChanged = true;
                            }
                            else if (iCol == SPLITTIMEINDEX)
                            {
                                splitsChanged = true;
                            }

                            if (iCol != SEGMENTNAMEINDEX)
                            {
                                shouldFix = true;
                            }

                            DataGridViewCell cell = runGrid.Rows[iRow].Cells[iCol];
                            ParsingResults parsingResults = ParseCell(valuesInRow[iCol - c], iRow, iCol, false);
                            if (parsingResults.Parsed)
                            {
                                cell.Value = parsingResults.Value;
                                runGrid.InvalidateCell(cell);
                            }
                        }
                    }
                }

                if (shouldFix)
                {
                    if (segmentsChanged && !splitsChanged)
                    {
                        FixSplitsFromSegments();
                    }

                    Fix();
                }
            }
        }
    }

    private void RemoveSelected()
    {
        foreach (object selectedObject in runGrid.SelectedCells)
        {
            var selectedCell = (DataGridViewCell)selectedObject;
            int selectedIndex = selectedCell.RowIndex;

            if (Run.Count <= 1 || selectedIndex >= Run.Count || selectedIndex < 0)
            {
                continue;
            }

            FixAfterDeletion(selectedIndex);
            if (selectedIndex == Run.Count - 1 && selectedIndex == runGrid.CurrentRow.Index)
            {
                runGrid.ClearSelection();
                runGrid.CurrentCell = runGrid.Rows[runGrid.CurrentRow.Index - 1].Cells[runGrid.CurrentCell.ColumnIndex];
                runGrid.CurrentCell.Selected = true;
            }

            if (Run[selectedIndex].Icon != null)
            {
                ImagesToDispose.Add(Run[selectedIndex].Icon);
            }

            SegmentList.RemoveAt(selectedIndex);
        }

        Fix();
        runGrid.Invalidate();

        SegmentRemovedOrAdded(null, null);
    }

    private void SwitchSegments(int segIndex)
    {
        ISegment firstSegment = SegmentList.ElementAt(segIndex);
        ISegment secondSegment = SegmentList.ElementAt(segIndex + 1);

        int maxIndex = Run.AttemptHistory.Select(x => x.Index).DefaultIfEmpty(0).Max();
        for (int runIndex = Run.GetMinSegmentHistoryIndex(); runIndex <= maxIndex; runIndex++)
        {
            //Remove both segment history elements if one of them has a null time and the other has has a non null time
            bool firstExists = firstSegment.SegmentHistory.TryGetValue(runIndex, out Time firstHistory);
            bool secondExists = secondSegment.SegmentHistory.TryGetValue(runIndex, out Time secondHistory);

            if (firstExists && secondExists
                && (firstHistory[TimingMethod.RealTime].HasValue != secondHistory[TimingMethod.RealTime].HasValue
                || firstHistory[TimingMethod.GameTime].HasValue != secondHistory[TimingMethod.GameTime].HasValue))
            {
                firstSegment.SegmentHistory.Remove(runIndex);
                secondSegment.SegmentHistory.Remove(runIndex);
            }
        }

        List<string> comparisonKeys = [.. firstSegment.Comparisons.Keys];
        foreach (string comparison in comparisonKeys)
        {
            //Fix the comparison times based on the new positions of the two segments
            Time previousTime = segIndex > 0 ? SegmentList.ElementAt(segIndex - 1).Comparisons[comparison] : new Time(TimeSpan.Zero, TimeSpan.Zero);
            Time firstSegmentTime = firstSegment.Comparisons[comparison] - previousTime;
            Time secondSegmentTime = secondSegment.Comparisons[comparison] - firstSegment.Comparisons[comparison];
            secondSegment.Comparisons[comparison] = new Time(previousTime + secondSegmentTime);
            firstSegment.Comparisons[comparison] = new Time(secondSegment.Comparisons[comparison] + firstSegmentTime);
        }

        SegmentList.Remove(secondSegment);
        SegmentList.Insert(segIndex, secondSegment);

        UpdateButtonsStatus();
    }

    private void FixAfterDeletion(int index)
    {
        FixWithTimingMethod(index, TimingMethod.RealTime);
        FixWithTimingMethod(index, TimingMethod.GameTime);
    }

    private void FixWithTimingMethod(int index, TimingMethod method)
    {
        int curIndex = index + 1;

        if (curIndex < Run.Count)
        {
            int maxIndex = Run.AttemptHistory.Select(x => x.Index).DefaultIfEmpty(0).Max();
            for (int runIndex = Run.GetMinSegmentHistoryIndex(); runIndex <= maxIndex; runIndex++)
            {
                curIndex = index + 1;
                //If a history element isn't there in the segment that's deleted, remove it from the next segment's history as well
                if (!Run[index].SegmentHistory.TryGetValue(runIndex, out Time segmentHistoryElement))
                {
                    if (Run[curIndex].SegmentHistory.ContainsKey(runIndex))
                    {
                        Run[curIndex].SegmentHistory.Remove(runIndex);
                    }

                    continue;
                }

                TimeSpan? curSegment = segmentHistoryElement[method];
                while (curSegment != null && curIndex < Run.Count)
                {
                    //Add the removed segment's history times to the next non null times
                    if (Run[curIndex].SegmentHistory.TryGetValue(runIndex, out Time segment) && segment[method] != null)
                    {
                        segment[method] = curSegment + segment[method];
                        Run[curIndex].SegmentHistory[runIndex] = segment;
                        break;
                    }

                    curIndex++;
                }
            }

            curIndex = index + 1;

            //Set the new Best Segment time to be the sum of the two Best Segments
            TimeSpan? minBestSegment = Run[index].BestSegmentTime[method] + Run[curIndex].BestSegmentTime[method];
            //Use any element in the history that has a lower time than this sum
            foreach (KeyValuePair<int, Time> history in Run[curIndex].SegmentHistory)
            {
                if (history.Value[method] < minBestSegment)
                {
                    minBestSegment = history.Value[method];
                }
            }

            Time newTime = Run[curIndex].BestSegmentTime;
            newTime[method] = minBestSegment;
            Run[curIndex].BestSegmentTime = newTime;
        }
    }

    private void TimesModified()
    {
        if (Run[^1].PersonalBestSplitTime.RealTime != PreviousPersonalBestTime.RealTime
            || Run[^1].PersonalBestSplitTime.GameTime != PreviousPersonalBestTime.GameTime)
        {
            Run.Metadata.RunID = null;
            PreviousPersonalBestTime = Run[^1].PersonalBestSplitTime;
        }

        RaiseRunEdited();
    }

    private void RaiseRunEdited()
    {
        if (IsInitialized)
        {
            Run.HasChanged = true;
            RunEdited?.Invoke(this, null);
        }
    }

    private void RunEditorDialog_Load(object sender, EventArgs e)
    {
        RebuildComparisonColumns();
        IsInitialized = true;
        UpdateButtonsStatus();
        FillCbxGameName();
        cbxGameName.UpdateUI();
        InitializeUseLayoutUI();
    }

    private void picGameIcon_MouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            RemoveIconMenu.Show(MousePosition);
        }
    }

    private void removeIconToolStripMenuItem_Click(object sender, EventArgs e)
    {
        SetGameIcon(null);
        RaiseRunEdited();
    }

    private void toolStripMenuItem1_Click(object sender, EventArgs e)
    {
        picGameIcon_DoubleClick(null, null);
    }

    private void btnRemove_Click(object sender, EventArgs e)
    {
        RemoveSelected();
    }

    private void downloadIconToolStripMenuItem_Click(object sender, EventArgs e)
    {
        try
        {
            SpeedrunComSharp.Game game = Run.Metadata.Game;
            if (game != null)
            {
                Image cover = game.Assets.GetIconImage();
                SetGameIcon(cover);
                RaiseRunEdited();
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        MessageBox.Show(T("Could not download the icon of the game!"), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void downloadBoxartToolStripMenuItem_Click(object sender, EventArgs e)
    {
        try
        {
            SpeedrunComSharp.Game game = Run.Metadata.Game;
            if (game != null)
            {
                Image cover = game.Assets.GetBoxartImage();
                SetGameIcon(cover);
                RaiseRunEdited();
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        try
        {
            Image cover = Twitch.Instance.GetGameBoxArt(cbxGameName.Text);
            if (cover != null)
            {
                SetGameIcon(cover);
                RaiseRunEdited();
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        MessageBox.Show(T("Could not download the box art of the game!"), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void openFromURLMenuItem_Click(object sender, EventArgs e)
    {
        string url = null;

        if (DialogResult.OK == InputBox.Show(T("Open Game Icon from URL"), T("URL:"), ref url))
        {
            try
            {
                var uri = new Uri(url);

                var request = (HttpWebRequest)WebRequest.Create(uri);

                using WebResponse response = request.GetResponse();
                using Stream stream = response.GetResponseStream();
                try
                {
                    var icon = Image.FromStream(stream);
                    SetGameIcon(icon);
                    RaiseRunEdited();
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                    MessageBox.Show(T("The URL was not recognized as an image."), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                MessageBox.Show(T("The Game Icon couldn't be downloaded."), T("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private void RebuildComparisonColumns()
    {
        while (runGrid.Columns.Count > CUSTOMCOMPARISONSINDEX)
        {
            runGrid.Columns.RemoveAt(CUSTOMCOMPARISONSINDEX);
        }

        foreach (string comparison in Run.CustomComparisons)
        {
            if (comparison != Model.Run.PersonalBestComparisonName)
            {
                AddComparisonColumn(comparison);
            }
        }
    }

    private void AddComparisonColumn(string name)
    {
        var column = new DataGridViewTextBoxColumn
        {
            Name = name
        };
        column.Width = Math.Max(100, column.GetPreferredWidth(DataGridViewAutoSizeColumnMode.ColumnHeader, true));
        column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        column.SortMode = DataGridViewColumnSortMode.NotSortable;
        var rightClickMenu = new ContextMenuStrip();
        var renameItem = new ToolStripMenuItem(T("Rename"));
        renameItem.Click += (s, e) => RenameComparison(column);
        var removeItem = new ToolStripMenuItem(T("Remove"));
        removeItem.Click += (s, e) => RemoveComparison(column);
        rightClickMenu.Items.Add(renameItem);
        rightClickMenu.Items.Add(removeItem);
        column.HeaderCell.ContextMenuStrip = rightClickMenu;
        runGrid.Columns.Add(column);
        RaiseRunEdited();
    }

    private void RenameComparison(DataGridViewTextBoxColumn column)
    {
        string name = column.Name;
        string newName = name;
        DialogResult dialogResult = InputBox.Show(T("Rename Comparison"), T("Comparison Name:"), ref newName);
        if (dialogResult == DialogResult.OK)
        {
            if (!Run.Comparisons.Contains(newName))
            {
                if (!SRLComparisonGenerator.IsRaceComparison(newName))
                {
                    column.Name = newName;
                    column.Width = Math.Max(100, column.GetPreferredWidth(DataGridViewAutoSizeColumnMode.ColumnHeader, true));
                    if (CurrentState.CurrentComparison == name)
                    {
                        CurrentState.CurrentComparison = newName;
                    }

                    Run.CustomComparisons[Run.CustomComparisons.IndexOf(name)] = newName;
                    foreach (ISegment segment in Run)
                    {
                        segment.Comparisons[newName] = segment.Comparisons[name];
                        segment.Comparisons.Remove(name);
                    }

                    var args = new RenameEventArgs
                    {
                        OldName = name,
                        NewName = newName
                    };
                    ComparisonRenamed(this, args);
                }
                else
                {
                    DialogResult result = MessageBox.Show(this, T("A Comparison name cannot start with [Race]."), T("Invalid Comparison Name"), MessageBoxButtons.RetryCancel, MessageBoxIcon.Error);
                    if (result == DialogResult.Retry)
                    {
                        RenameComparison(column);
                    }
                }
            }
            else if (newName != name)
            {
                DialogResult result = MessageBox.Show(this, T("A Comparison with this name already exists."), T("Comparison Already Exists"), MessageBoxButtons.RetryCancel, MessageBoxIcon.Error);
                if (result == DialogResult.Retry)
                {
                    RenameComparison(column);
                }
            }
        }

        RaiseRunEdited();
    }

    private void RemoveComparison(DataGridViewTextBoxColumn column)
    {
        string name = column.Name;
        runGrid.Columns.Remove(column);
        Run.CustomComparisons.Remove(name);

        if (CurrentState.CurrentComparison == name)
        {
            CurrentState.CurrentComparison = Model.Run.PersonalBestComparisonName;
        }

        var args = new RenameEventArgs
        {
            OldName = name,
            NewName = "Current Comparison"
        };
        ComparisonRenamed(this, args);

        foreach (ISegment segment in Run)
        {
            segment.Comparisons.Remove(name);
        }

        RaiseRunEdited();
    }

    private void btnAddComparison_Click(object sender, EventArgs e)
    {
        string name = "";
        DialogResult result = InputBox.Show(T("New Comparison"), T("Comparison Name:"), ref name);
        if (result == DialogResult.OK)
        {
            if (!Run.Comparisons.Contains(name))
            {
                if (!SRLComparisonGenerator.IsRaceComparison(name))
                {
                    AddComparisonColumn(name);
                    Run.CustomComparisons.Add(name);
                }
                else
                {
                    result = MessageBox.Show(this, T("A Comparison name cannot start with [Race]."), T("Invalid Comparison Name"), MessageBoxButtons.RetryCancel, MessageBoxIcon.Error);
                    if (result == DialogResult.Retry)
                    {
                        btnAddComparison_Click(sender, e);
                    }
                }
            }
            else
            {
                result = MessageBox.Show(this, T("A Comparison with this name already exists."), T("Comparison Already Exists"), MessageBoxButtons.RetryCancel, MessageBoxIcon.Error);
                if (result == DialogResult.Retry)
                {
                    btnAddComparison_Click(sender, e);
                }
            }
        }
    }

    private void TabSelected(object sender, TabControlEventArgs e)
    {
        Padding margin = tabControl.Margin;
        if (IsGridTab)
        {
            margin.Bottom = 0;
            tabControl.Margin = margin;
            UpdateSegmentList();
            tableLayoutPanel1.SetRowSpan(tabControl, 1);
            runGrid.Visible = true;
            runGrid.Invalidate();
            if (IsHistoryMode)
            {
                InvalidateHistoryCache();
                runGrid.Invalidate();
            }
        }
        else
        {
            runGrid.Visible = false;
            tableLayoutPanel1.SetRowSpan(tabControl, 9);
            metadataControl.RefreshInformation();
            margin.Bottom = 10;
            tabControl.Margin = margin;
        }
    }

    protected void RefreshAutoSplittingUI()
    {
        lblDescription.Text = Run.AutoSplitter == null
            ? T("There is no Auto Splitter available for this game.")
            : T(Run.AutoSplitter.Description);
        btnActivate.Text = CanDeactivateAutoSplitter
            ? T("Deactivate")
            : T("Activate");
        btnActivate.Enabled = Run.AutoSplitter != null;
        btnSettings.Enabled = Run.IsAutoSplitterActive() && Run.AutoSplitter.Component.GetSettingsControl(LayoutMode.Vertical) != null;
        btnUpdate.Enabled = Run.AutoSplitter != null && !IsAutoSplitterActivationPending;
        btnWebsite.Visible = Run.AutoSplitter?.Website != null;

        tableLayoutPanel1.SetColumnSpan(lblDescription, 4);
        tableLayoutPanel1.SetColumn(flowLayoutPanel1, 5);
        tableLayoutPanel1.SetColumnSpan(flowLayoutPanel1, 5);
    }

    private bool IsAutoSplitterActivationPending => _autoSplitterActivation is { IsCompleted: false }
        && CurrentState.Settings.ActiveAutoSplitters.Contains(Run.GameName);

    private bool CanDeactivateAutoSplitter => Run.IsAutoSplitterActive() || IsAutoSplitterActivationPending;

    private void btnActivate_Click(object sender, EventArgs e)
    {
        // The button and its panel defer validation so the click keeps its displayed action
        // even when committing the game name starts activation.
        bool deactivate = CanDeactivateAutoSplitter;
        if (!Validate() || Run.AutoSplitter == null)
        {
            return;
        }
        if (deactivate)
        {
            CurrentState.Settings.ActiveAutoSplitters.Remove(Run.GameName);
            DeactivateAutoSplitter();
        }
        else
        {
            if (!CurrentState.Settings.ActiveAutoSplitters.Contains(Run.GameName))
            {
                CurrentState.Settings.ActiveAutoSplitters.Add(Run.GameName);
            }
            try
            {
                AutoSplitterUpdateForm.Run(
                    this,
                    "Activating Auto Splitter",
                    progress => _autoSplitterActivation = Run.AutoSplitter.ActivateAsync(CurrentState, progress));
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                MessageBox.Show(this, ex.Message, T("Activation Failed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        RefreshAutoSplittingUI();
    }

    private async void btnUpdate_Click(object sender, EventArgs e)
    {
        if (Run.AutoSplitter == null)
        {
            return;
        }

        AutoSplitter splitter = Run.AutoSplitter;
        string game = Run.GameName;
        updatingAutoSplitter = true;
        bool wasActive = Run.IsAutoSplitterActive();
        bool succeeded = false;
        bool failedWithException = false;
        string failureMessage = null;
        btnActivate.Enabled = false;
        btnSettings.Enabled = false;
        btnUpdate.Enabled = false;

        using var progressForm = new AutoSplitterUpdateForm();
        progressForm.Show(this);
        try
        {
            if (wasActive)
            {
                DeactivateAutoSplitter();
            }

            var progress = new Progress<AutoSplitterUpdateProgress>(progressForm.UpdateProgress);
            succeeded = await splitter.ForceUpdateAsync(progress).ConfigureAwait(true);

            if (wasActive && !IsDisposed && CurrentState.Run == Run && Run.GameName == game
                && Run.AutoSplitter == splitter && CurrentState.Settings.ActiveAutoSplitters.Contains(game))
            {
                Run.AutoSplitter.ActivateFromLocal(CurrentState);
                SetAutoSplitterSettings();
            }
        }
        catch (Exception ex)
        {
            failedWithException = true;
            failureMessage = string.Format(T("The Auto Splitter update failed: {0}"), ex.Message);
            Log.Error(ex);
        }
        finally
        {
            updatingAutoSplitter = false;
            if (!progressForm.IsDisposed)
            {
                progressForm.Close();
            }

            if (!IsDisposed)
            {
                RefreshAutoSplitter();
            }
        }

        if (IsDisposed || CurrentState.Run != Run || Run.AutoSplitter != splitter || Run.GameName != game)
        {
            return;
        }

        if (succeeded)
        {
            MessageBox.Show(
                this,
                T("The Auto Splitter was updated successfully."),
                T("Update complete."),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(
                this,
                failureMessage ?? T("The Auto Splitter update failed. Check the log for details."),
                T("Update Failed"),
                MessageBoxButtons.OK,
                failedWithException ? MessageBoxIcon.Error : MessageBoxIcon.Warning);
        }
    }

    private void SetAutoSplitterSettings()
    {
        if (Run.AutoSplitter.IsActivated
        && Run.AutoSplitterSettings != null
        && Run.AutoSplitterSettings.GetAttribute("gameName") == cbxGameName.Text)
        {
            Run.AutoSplitter.Component.SetSettings(Run.AutoSplitterSettings);
        }
    }

    private void btnSettings_Click(object sender, EventArgs e)
    {
        var dialog = new ComponentSettingsDialog(Run.AutoSplitter.Component);
        DialogResult result = dialog.ShowDialog();
        if (result == DialogResult.OK)
        {
            var document = new XmlDocument();
            XmlElement autoSplitterSettings = document.CreateElement("AutoSplitterSettings");
            autoSplitterSettings.InnerXml = Run.AutoSplitter.Component.GetSettings(document).InnerXml;
            autoSplitterSettings.Attributes.Append(SettingsHelper.ToAttribute(document, "gameName", Run.GameName));
            Run.AutoSplitterSettings = autoSplitterSettings;
            Run.HasChanged = true;
        }
    }

    private void btnWebsite_Click(object sender, EventArgs e)
    {
        var url = new Uri(Run.AutoSplitter.Website);
        if (url.Scheme is "http" or "https")
        {
            try
            {
                Process.Start(Run.AutoSplitter.Website);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
            }
        }
    }

    private void btnMoveUp_Click(object sender, EventArgs e)
    {
        List<DataGridViewCell> selectedCells = [.. runGrid.SelectedCells.Cast<DataGridViewCell>().OrderBy(o => o.RowIndex)];

        int selectedInd = selectedCells[0].RowIndex;
        bool currCell = false;

        if (selectedCells != null)
        {
            foreach (DataGridViewCell selectedCell in selectedCells)
            {
                selectedInd = selectedCell.RowIndex;
                if (selectedInd > 0)
                {
                    SwitchSegments(selectedInd - 1);

                    if (!currCell)
                    {
                        runGrid.CurrentCell = runGrid.Rows[selectedInd - 1].Cells[runGrid.CurrentCell.ColumnIndex];
                        currCell = true;
                    }

                    runGrid.Rows[selectedInd - 1].Cells[runGrid.CurrentCell.ColumnIndex].Selected = true;
                }
            }
        }

        Fix();
    }

    private void btnMoveDown_Click(object sender, EventArgs e)
    {
        List<DataGridViewCell> selectedCells = [.. runGrid.SelectedCells.Cast<DataGridViewCell>().OrderByDescending(o => o.RowIndex)];

        int selectedInd = selectedCells[0].RowIndex;
        bool currCell = false;

        if (selectedCells != null)
        {
            foreach (DataGridViewCell selectedCell in selectedCells)
            {
                selectedInd = selectedCell.RowIndex;
                if (selectedInd < SegmentList.Count - 1)
                {
                    SwitchSegments(selectedInd);

                    if (!currCell)
                    {
                        runGrid.CurrentCell = runGrid.Rows[selectedInd + 1].Cells[runGrid.CurrentCell.ColumnIndex];
                        currCell = true;
                    }

                    runGrid.Rows[selectedInd + 1].Cells[runGrid.CurrentCell.ColumnIndex].Selected = true;
                }
            }
        }

        Fix();
    }

    private void btnImportComparison_Click(object sender, EventArgs e)
    {
        ImportComparisonMenu.Show(MousePosition);
    }

    private void fromFileToolStripMenuItem_Click(object sender, EventArgs e)
    {
        var runImporter = new FileRunImporter();
        ImportClick(runImporter);
    }

    private void fromURLToolStripMenuItem_Click(object sender, EventArgs e)
    {
        var runImporter = new URLRunImporter();
        ImportClick(runImporter);
    }

    private void ImportClick(IRunImporter importer)
    {
        string name = importer.ImportAsComparison(Run, this);
        if (name != null)
        {
            AddComparisonColumn(name);
        }
    }

    private void btnOther_Click(object sender, EventArgs e)
    {
        OtherMenu.Show(MousePosition);
    }

    private void clearHistoryToolStripMenuItem_Click(object sender, EventArgs e)
    {
        Run.ClearHistory();
        Fix();
        RaiseRunEdited();
        MessageBox.Show(this, T("History cleared!"), T("History cleared"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void clearTimesToolStripMenuItem_Click(object sender, EventArgs e)
    {
        tbxAttempts.Text = "0";
        Run.ClearTimes();
        RebuildComparisonColumns();
        Fix();
        TimesModified();
        MessageBox.Show(this, T("Times cleared!"), T("Times cleared"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void cleanSumOfBestToolStripMenuItem_Click(object sender, EventArgs e)
    {
        bool alwaysCancel = false;
        var pastResponses = new Dictionary<string, bool>();
        bool userWasPrompted = false;
        bool callback(SumOfBest.CleanUpCallbackParameters parameters)
        {
            userWasPrompted = true;
            if (!alwaysCancel)
            {
                var formatter = new ShortTimeFormatter();
                string messageText = formatter.Format(parameters.timeBetween) + " " + T("between") + " "
                    + (parameters.startingSegment != null ? parameters.startingSegment.Name : T("the start of the run")) + " " + T("and") + " " + parameters.endingSegment.Name
                    + (parameters.combinedSumOfBest != null ? T(", which is faster than the Combined Best Segments of ") + formatter.Format(parameters.combinedSumOfBest) : "");
                if (parameters.attempt.Ended.HasValue)
                {
                    messageText += T(" in a run on ") + parameters.attempt.Ended.Value.Time.ToLocalTime().ToString("M/d/yyyy");
                }

                if (!pastResponses.ContainsKey(messageText))
                {
                    DialogResult result = MessageBox.Show(
                        this,
                        string.Format(
                            T("You had a {0} segment time of {1}. Do you think that this segment time is inaccurate and should be removed?"),
                            parameters.method == TimingMethod.RealTime ? T("Real Time") : T("Game Time"),
                            messageText),
                        T("Remove Time From Segment History?"),
                        MessageBoxButtons.YesNoCancel,
                        MessageBoxIcon.Question);
                    if (result == DialogResult.Yes)
                    {
                        pastResponses.Add(messageText, true);
                        return true;
                    }
                    else if (result == DialogResult.No)
                    {
                        pastResponses.Add(messageText, false);
                        return false;
                    }

                    alwaysCancel = true;
                }
                else
                {
                    return pastResponses[messageText];
                }
            }

            return false;
        }

        SumOfBest.Clean(Run, callback);
        RaiseRunEdited();
        if (!userWasPrompted)
        {
            MessageBox.Show(
                this,
                T("No times to clean. There are no potentially invalid segment history elements in the Sum of Best."),
                T("No times to clean"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
           );
        }
    }

    private void ClickControl(object sender, EventArgs e)
    {
        cbxGameName.CloseDropDown();
    }

    private void SetClickEvents(Control control)
    {
        foreach (Control childControl in control.Controls)
        {
            if (childControl is Label or TableLayoutPanel or PictureBox or FlowLayoutPanel)
            {
                SetClickEvents(childControl);
            }
        }

        control.Click += ClickControl;
    }

    private void runGrid_DragDrop(object sender, DragEventArgs e)
    {
        if (DragIsValid(e))
        {
            Point dgvPos = runGrid.PointToClient(new Point(e.X, e.Y));
            DataGridView.HitTestInfo info = runGrid.HitTest(dgvPos.X, dgvPos.Y);
            string imagePath = (e.Data.GetData(DataFormats.FileDrop) as string[])?[0];
            ChangeImage(info.RowIndex, imagePath, false);
            runGrid.Refresh();
        }
    }

    private void runGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effect = DragIsValid(e) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private bool DragIsValid(DragEventArgs e)
    {
        Point dgvPos = runGrid.PointToClient(new Point(e.X, e.Y));
        DataGridView.HitTestInfo info = runGrid.HitTest(dgvPos.X, dgvPos.Y);
        string imagePath = (e.Data.GetData(DataFormats.FileDrop) as string[])?[0];

        return e.Data.GetDataPresent(DataFormats.FileDrop)
            && info.ColumnIndex != -1
            && runGrid.Columns[info.ColumnIndex] is DataGridViewImageColumn
            && info.Type == DataGridViewHitTestType.Cell;
    }

    private void cbxGameName_Validated(object sender, EventArgs e)
    {
        GameName = cbxGameName.Text;
        RefreshAutoSplitter();
    }

    private void btnDeleteAttempt_Click(object sender, EventArgs e)
    {
        if (cbxAttemptSelect.SelectedItem is not AttemptComboItem item)
            return;

        int attemptIndex = item.Attempt.Index;
        DialogResult result = MessageBox.Show(
            string.Format(T("Are you sure you want to delete attempt #{0}?"), attemptIndex),
            T("Confirm Deletion"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (result != DialogResult.Yes)
            return;

        AttemptDeletionHelper.DeleteAttempt(Run, attemptIndex);
        Run.FixSplits();
        RaiseRunEdited();
        PopulateMonthFilter();
        RefreshHistoryList();

        // If no more attempts, exit history mode
        if (cbxAttemptSelect.Items.Count == 0)
        {
            SwitchToNormalMode();
        }
    }

    private void btnToggleHistory_Click(object sender, EventArgs e)
    {
        bool show = !pnlHistory.Visible;
        tableLayoutPanel1.RowStyles[6].Height = show ? 60F : 0F;
        pnlHistory.Visible = show;
        btnToggleHistory.Text = show ? T("History ▲") : T("History ▼");
        if (show)
        {
            currentPage = 1;
            PopulateMonthFilter();
            RefreshHistoryList();
        }
        else
        {
            SwitchToNormalMode();
        }

        UpdateButtonsStatus();
    }

    private void RunEditorDialog_FormClosing(object sender, FormClosingEventArgs e)
    {
        FillCbxGameTaskToken.Cancel();
    }
}

public class CustomAutoCompleteComboBox : ComboBox
{
    private ToolStripDropDown _dropDown = null;
    private ListBox _box = null;
    private readonly Form form;
    private readonly SemaphoreSlim refreshDropDown;
    private string currentText = "";
    private string previousText = "";
    private bool taskCanceled = false;

    public IList<string> MyAutoCompleteSource { get; set; } = null;

    public Func<string, string[]> GetAllItemsForText { get; set; }

    public CustomAutoCompleteComboBox(Form controlForm) : base()
    {
        form = controlForm;
        form.FormClosed += Form_FormClosed;
        refreshDropDown = new SemaphoreSlim(0, 1);
    }

    private void Form_FormClosed(object sender, FormClosedEventArgs e)
    {
        taskCanceled = true;
        TryReleaseRefreshDropDown();
    }

    public void UpdateUI()
    {
        previousText = currentText;

        Task.Factory.StartNew(() =>
            {
                while (true)
                {
                    refreshDropDown.Wait();
                    if (taskCanceled || IsDisposed)
                    {
                        return;
                    }

                    string text = currentText;
                    string[] legalStrings = GetAllItemsForText(text);

                    if (currentText == text && previousText != text)
                    {
                        if (text != "" && legalStrings.Count() > 0 && text != legalStrings[0])
                        {
                            form.InvokeIfRequired(() =>
                            {
                                _box.Items.Clear();
                                _box.Items.AddRange(legalStrings);
                                DroppedDown = false;
                                _dropDown.Show(this, new Point(0, Height));
                                previousText = text;
                            });

                        }
                        else
                        {
                            form.InvokeIfRequired(CloseDropDown);
                        }
                    }
                }
            });
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);

        _dropDown.AutoClose = false;

        currentText = Text;
        TryReleaseRefreshDropDown();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        if (!_dropDown.Focused)
        {
            CloseDropDown();
        }
    }

    private void TryReleaseRefreshDropDown()
    {
        if (refreshDropDown.CurrentCount == 0)
        {
            refreshDropDown.Release();
        }
    }

    public void CloseDropDown()
    {
        _dropDown.Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Down)
        {
            if (_box.Items.Count > 0)
            {
                SelectedItem = _box.Items[0];
            }

            CloseDropDown();
        }

        if (e.KeyCode is Keys.Down or Keys.Up)
        {
            e.SuppressKeyPress = true;
        }

        base.OnKeyDown(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _dropDown = new ToolStripDropDown();
        _box = new ListBox
        {
            Width = Width
        };
        _box.Click += (sender, arg) =>
        {
            Text = _box.SelectedItem as string;
            _dropDown.Close();
        };
        var host = new ToolStripControlHost(_box)
        {
            AutoSize = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _dropDown.Items.Add(host);
        _dropDown.Height = _box.Height;
        _dropDown.AutoSize = false;
        _dropDown.Margin = Padding.Empty;
        _dropDown.Padding = Padding.Empty;
        _dropDown.Size = host.Size = _box.Size;
    }
}
