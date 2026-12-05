using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Comentality.Xtb.About;
using Microsoft.Xrm.Sdk;
using McTools.Xrm.Connection;
using PluginStepCodegen.Logic;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;
using Label = System.Windows.Forms.Label;

namespace PluginStepCodegen
{
    public partial class PluginStepCodegenControl : PluginControlBase, IAboutPlugin
    {
        private List<AssemblyInfo> _assemblies = new List<AssemblyInfo>();

        /// <summary>Types already fetched, keyed by assembly, so re-checking one costs nothing.</summary>
        private readonly Dictionary<Guid, List<PluginTypeInfo>> _typesByAssembly = new Dictionary<Guid, List<PluginTypeInfo>>();

        /// <summary>
        /// Registered classes with no steps, from every assembly fetched so far. They are in no
        /// list and nothing is written for them; this exists so the folder's copy of one is
        /// reported as what it is rather than as a class nobody registered.
        /// </summary>
        private readonly HashSet<string> _steplessClassNames = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Each stepped entity's current columns, fetched alongside its steps and kept for the
        /// session. What lets the comment say "(all columns except: ...)" instead of reciting
        /// seventy names. Entities the fetch could not answer for are simply absent, and the
        /// comment falls back to the plain list.
        /// </summary>
        private readonly Dictionary<string, EntityColumnsInfo> _columnsByEntity = new Dictionary<string, EntityColumnsInfo>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The assemblies being documented. Kept apart from the list, which shows only what the
        /// two switches and the filter box let through, and outlives all three.
        /// </summary>
        private readonly HashSet<Guid> _checkedAssemblies = new HashSet<Guid>();

        /// <summary>
        /// Classes the user took out. Held as the exception rather than the rule, because a class
        /// arrives checked and has to survive the list being rebuilt around it.
        /// </summary>
        private readonly HashSet<Guid> _excludedTypes = new HashSet<Guid>();

        /// <summary>Set while code, not the user, is ticking boxes.</summary>
        private bool _rendering;

        /// <summary>
        /// Bumped whenever what has been fetched stops being an answer to the question now being
        /// asked - a load, or a refresh. A fetch carries the generation it was started in and is
        /// dropped on arrival if that is no longer the current one.
        ///
        /// The scan has had this since it existed, because a folder read is obviously slow. The
        /// environment is slow for the same reasons and more of them, and without it the older of
        /// two answers in the air can land last and be believed - and then never be asked again,
        /// because the id it wrote is in the cache and the cache is what "already fetched" means.
        /// </summary>
        private int _fetchGeneration;

        /// <summary>
        /// Assemblies whose steps have been asked for and not been answered for. Two jobs: it is
        /// what makes a second tick wait for the first fetch rather than start another one that
        /// asks for the same rows again, and it is how the panes know they are describing a list
        /// that is not all there yet.
        /// </summary>
        private readonly HashSet<Guid> _typesInFlight = new HashSet<Guid>();

        /// <summary>
        /// The background survey: the rows on screen that nobody ticked, read a chunk at a time
        /// so every row has its Source numbers. It shares the one lane with the ticks and gives
        /// way to them; these are the assemblies its chunk out right now has asked for.
        /// </summary>
        private readonly HashSet<Guid> _surveyInFlight = new HashSet<Guid>();

        /// <summary>
        /// Assemblies whose classes could not be read this generation, and why. Nobody asked for
        /// a survey, so a failed chunk raises no dialog; this is what stops the lane asking for
        /// the same rows in a loop, and what the Source cell's "?" explains. A tick asks again.
        /// </summary>
        private readonly Dictionary<Guid, string> _surveyFailed = new Dictionary<Guid, string>();

        /// <summary>
        /// Ticked assemblies whose fetch was cancelled or failed. Neither lane asks for them
        /// again until they are ticked again, which is what the status line tells somebody to do.
        /// </summary>
        private readonly HashSet<Guid> _calledOff = new HashSet<Guid>();

        /// <summary>Calls off the survey's chunk, for Load, Refresh and closing the tab.</summary>
        private System.Threading.CancellationTokenSource _surveyCancel;

        /// <summary>
        /// How many assemblies a survey chunk asks for. A tick made meanwhile waits for at most
        /// one chunk, which is the same four round trips a tick costs.
        /// </summary>
        private const int SurveyChunk = 10;

        /// <summary>
        /// Set when what settled was a tick, which rebuilds the class list. A filter or a switch
        /// only lets new rows into the survey, and leaves the class list where it is scrolled.
        /// </summary>
        private bool _settleRenders;

        /// <summary>Set between pressing Load or Refresh and the assembly list arriving.</summary>
        private bool _loadingAssemblies;

        /// <summary>Set once the assembly list has been fetched at all, which is what Refresh needs.</summary>
        private bool _loaded;

        /// <summary>
        /// What is being done to the source folder right now, in the hint's own words, or null
        /// when nothing is. A write and the definitions file are both work on the same folder
        /// and both may be talking to a share, so they take turns and say which is which.
        /// </summary>
        private string _folderBusy;

        /// <summary>
        /// The last path the filesystem was asked about, and what it said. Answered on a worker
        /// by <see cref="StartScan"/> and only read from here, because the folder may be a share
        /// that takes seconds to say "no" and this is read on every keystroke.
        /// </summary>
        private string _folderProbed;
        private bool _folderThere;

        /// <summary>
        /// Why the last fetch did not answer, in the status line's own words. A dialog is read
        /// once and dismissed; what is left behind has to say why the list is empty, or the tool
        /// looks like it is telling you the environment has nothing in it.
        /// </summary>
        private string _fetchTrouble;

        /// <summary>
        /// Whether the environment still owes an answer. Everything that would act on the
        /// registrations - Write, and the judgement that a class in the folder is registered by
        /// nothing - has to wait for this to be false.
        /// </summary>
        private bool Outstanding
        {
            get { return _loadingAssemblies || TickedLoading > 0; }
        }

        /// <summary>
        /// How many ticked assemblies are on their way, down either lane. A survey of rows
        /// nobody ticked never holds back Write; a ticked row riding in a survey chunk does.
        /// </summary>
        private int TickedLoading
        {
            get { return _typesInFlight.Count + _surveyInFlight.Count(_checkedAssemblies.Contains); }
        }

        /// <summary>
        /// Whether the survey still owes rows on screen their classes. Holds back the two
        /// findings that are claims about every registration there is - "In folder, not
        /// registered" and "Registered, no steps" - on top of what <see cref="Outstanding"/>
        /// holds back.
        /// </summary>
        private bool SurveyPending
        {
            get { return Outstanding || _surveyInFlight.Count > 0 || SurveyTargets().Count > 0; }
        }

        /// <summary>
        /// What the survey would read next: the rows the switches and the filter show, minus what
        /// is fetched, on its way, failed, or called off. Nothing at all without a connection or
        /// an assembly list, which is every harness that fills the control by hand.
        /// </summary>
        private List<Guid> SurveyTargets()
        {
            if (Service == null || !_loaded || _loadingAssemblies)
            {
                return new List<Guid>();
            }

            return _lvAssemblies.Items.Cast<ListViewItem>()
                .Select(i => ((AssemblyInfo)i.Tag).Id)
                .Where(id => !_typesByAssembly.ContainsKey(id) && !_typesInFlight.Contains(id)
                             && !_surveyInFlight.Contains(id) && !_surveyFailed.ContainsKey(id)
                             && !_calledOff.Contains(id))
                .ToList();
        }

        private bool _splittersLaid;

        /// <summary>Kept in fields because a control does not own the font it is handed.</summary>
        private readonly Font _listFont = new Font("Segoe UI", 9f);
        /// <summary>
        /// The mark after the name of a row that was not on the list last time. Drawn rather
        /// than shipped, so it is the list's own colour at the list's own size.
        /// </summary>
        private Bitmap _newMark;
        private Bitmap _profiledMark;
        private readonly Font _codeFont = new Font("Consolas", 9f);
        /// <summary>A size up from the toolbar's own, so the dagger reads as a mark rather than a speck.</summary>
        private readonly Font _daggerFont = new Font("Segoe UI", 11f);
        /// <summary>Loaded before the UI is built, because the experimental menu's check marks read from it.</summary>
        private ExperimentalSettings _experimental = new ExperimentalSettings();
        private Button _btnExperimental;
        private ContextMenuStrip _experimentalMenu;
        private Button _btnAbout;
        private Image _houseMark;
        private ToolTip _aboutTip;

        private SplitContainer _mainSplit;
        private SplitContainer _leftSplit;
        private SplitContainer _rightSplit;
        private Button _btnLoadAssemblies;
        private Button _btnRefresh;
        private CheckBox _chkShowMicrosoft;
        private CheckBox _chkShowManaged;
        private TextBox _txtFilter;
        private CheckBox _chkAllAssemblies;
        private Label _lblStatus;

        /// <summary>The status line's counts said out in full, for its tip; null when the line says it all.</summary>
        private string _statusNote;
        private ListView _lvAssemblies;
        private ListView _lvTypes;

        /// <summary>
        /// Checking a box fires one event per box, and selecting the whole list fires one per row.
        /// This waits for the flurry to end so the environment is asked once.
        /// </summary>
        private Timer _checkSettled;

        /// <summary>
        /// The preview redraws itself from whatever is ticked, and colouring it costs a pass over
        /// the whole buffer, so a run of ticks waits for its own end the same way.
        /// </summary>
        private Timer _previewSettled;

        /// <summary>
        /// A class untick is one XML write; selecting the whole list and pressing space is one
        /// per row. This waits for the run to end so the memory is written once.
        /// </summary>
        private Timer _memorySettled;

        private TableLayoutPanel _toolbar;
        private TextBox _txtFolder;
        private Button _btnBrowse;
        private Label _lblScanStatus;
        private ListView _lvSource;
        private Button _btnPreviewToggle;
        private RadioButton _rbAttributes;
        private RadioButton _rbComment;
        private Button _btnWrite;
        private Button _btnCreateDefinitions;
        private CheckBox _chkWriteAmbiguous;
        private Label _lblWriteHint;
        private RichTextBox _txtPreview;

        /// <summary>A folder path is typed a character at a time; the scan waits for the last one.</summary>
        private Timer _scanSettled;

        /// <summary>The latest look at the source folder, null until there is one to look at.</summary>
        private FolderScan _scan;

        /// <summary>Bumped whenever a scan starts, so a slow one landing late is thrown away.</summary>
        private int _scanGeneration;

        /// <summary>
        /// The width each list's columns take to show their widest line, from the last fit. A
        /// column is never laid out wider than this, nor dragged past it.
        /// </summary>
        private readonly Dictionary<ListView, int[]> _columnNaturals = new Dictionary<ListView, int[]>();

        /// <summary>What each pane needs to show its widest line, from the last fit.</summary>
        private int _leftNatural;
        private int _sourceNatural;
        private int _previewNatural;

        /// <summary>
        /// A pane somebody dragged, at the width they left it. Kept across fits, because the panes
        /// are refitted on every render and a drag undone by the next tick is no drag at all, and
        /// left out of the sharing when the window is short: in a tight window the drag is
        /// somebody saying which pane the room should go to. Dragged out to its content it stays
        /// open as the content grows, which is what int.MaxValue here means.
        /// </summary>
        private int? _leftPin;
        private int? _sourcePin;

        /// <summary>
        /// A load lands in pieces - the assemblies, their classes, the scan - and each piece can
        /// move a splitter, which reflows the toolbars and everything right of it. The fit waits
        /// for the run to end the way the preview does, so a burst moves them once.
        /// </summary>
        private Timer _fitSettled;

        /// <summary>
        /// What each list held when it was last measured. Most fits follow a render that put the
        /// same rows back, and a resize changes no content at all; measuring repaints the list,
        /// and on a busy machine that is long enough to make a click land late.
        /// </summary>
        private readonly Dictionary<ListView, KeyValuePair<string, int>> _measuredContent = new Dictionary<ListView, KeyValuePair<string, int>>();
        private bool _previewChanged = true;

        /// <summary>The splitter is being dragged by hand, as opposed to moved by a fit or a resize.</summary>
        private bool _draggingLeft;
        private bool _draggingSource;

        /// <summary>Set while one list's selection is being echoed into the other.</summary>
        private bool _syncingSelection;

        /// <summary>
        /// Set while the remembered mode is put back, so the radio's handler does not rescan
        /// and save from the middle of a restore. The load that follows renders everything
        /// in the restored mode anyway.
        /// </summary>
        private bool _restoringMode;

        /// <summary>
        /// The folder whose files last decided the mode. Asked once per folder, on the first
        /// scan that finds any output in it: a rescan of the same folder - after a write, or a
        /// tick - must not flip back a mode somebody chose in order to turn the files over.
        /// </summary>
        private string _modeReadFrom;

        /// <summary>What the scan status line adds when the files decided the mode.</summary>
        private string _modeNote;

        /// <summary>Where each class's block sits in the preview, while the preview is the classes.</summary>
        private readonly Dictionary<Guid, KeyValuePair<int, int>> _previewBlocks = new Dictionary<Guid, KeyValuePair<int, int>>();
        private Guid _previewMarked;
        private static readonly Color PreviewMarkColor = Color.FromArgb(255, 246, 191);

        /// <summary>
        /// Classes whose file carries this tool's output and no longer agrees with the
        /// registration, worked out once per render and read by all three panes. Recomputing it
        /// per pane would splice every matched file twice more for the same answer.
        /// </summary>
        private readonly HashSet<Guid> _staleTypes = new HashSet<Guid>();

        /// <summary>What a Write would do to each matched class, from the same render.</summary>
        private readonly Dictionary<Guid, CodeFileWriter.WriteState> _writeStates = new Dictionary<Guid, CodeFileWriter.WriteState>();

        /// <summary>
        /// Which environment's memory the tool is keeping, or null while it is keeping none -
        /// before the first load, and in a harness that has no connection. Taken once, when the
        /// assemblies are loaded, and saved under from then on: a connection switched under a
        /// list that was never reloaded must not file that list's ids under the new environment.
        /// </summary>
        private string _memoryKey;

        /// <summary>
        /// What the environment's memory said when it was read, and never touched afterwards.
        /// Every "new" is judged against this. Judging against the file would unmark everything
        /// at the first save, since a save writes today's list down as seen.
        /// </summary>
        private HashSet<Guid> _rememberedAssemblies;
        private HashSet<Guid> _rememberedFetched;
        private HashSet<Guid> _rememberedTypes;

        /// <summary>
        /// The rows that were marked new last time and never acknowledged, from the same read.
        /// A new row nobody looked at is new again: missing one in a session must not be what
        /// makes it old.
        /// </summary>
        private HashSet<Guid> _rememberedUnreadAssemblies;
        private HashSet<Guid> _rememberedUnreadTypes;

        /// <summary>
        /// The rows acknowledged this session: an assembly ticked, selected or hovered until its
        /// tip showed, a class selected or hovered. Their mark stays for the session either way;
        /// this only decides whether they are new again next time.
        /// </summary>
        private readonly HashSet<Guid> _readAssemblies = new HashSet<Guid>();
        private readonly HashSet<Guid> _readTypes = new HashSet<Guid>();

        /// <summary>
        /// The rows that were not there the last time this environment was open. Kept for the
        /// whole session, because a mark that went away on the first tick would never be read.
        /// </summary>
        private readonly HashSet<Guid> _newAssemblies = new HashSet<Guid>();
        private readonly HashSet<Guid> _newTypes = new HashSet<Guid>();

        private static readonly Color GlyphGreen = Color.FromArgb(26, 127, 55);
        private static readonly Color GlyphAmber = Color.FromArgb(154, 103, 0);
        private static readonly Color GlyphRed = Color.Firebrick;

        public PluginStepCodegenControl()
        {
            try
            {
                ExperimentalSettings loaded;
                if (SettingsManager.Instance.TryLoad(typeof(PluginStepCodegenControl), out loaded) && loaded != null)
                {
                    _experimental = loaded;
                }
            }
            catch (Exception)
            {
                // Nothing has been built yet, so a throw here is a tab that never opens and
                // gives no reason. A settings file that cannot be read is not worth that: the
                // defaults are what a first run gets anyway, and saving writes them back.
            }

            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            _mainSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel1
            };

            // ===== LEFT: assemblies (top) + plugin types (bottom) =====
            _leftSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal
            };

            // Laid out rather than positioned: the pane is a splitter away from any width, and at
            // fixed coordinates the filter and the status line are either clipped or adrift.
            var leftToolbar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 3,
                Padding = new Padding(5, 5, 5, 3)
            };
            leftToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            leftToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            // Sized to their captions rather than round numbers: with Refresh beside it, the row
            // has to fit the pane at its resting width or the switches fall to a second line.
            _btnLoadAssemblies = new Button
            {
                Text = "Load Assemblies",
                Width = 122,
                Height = 26,
                Margin = new Padding(0, 0, 6, 4)
            };
            _btnLoadAssemblies.Click += BtnLoadAssemblies_Click;

            // Rereads the environment without resetting the session: what is ticked, what is
            // excluded, the filter and the folder all survive. For the loop this tool lives in -
            // register from the IDE, come back, refresh, write.
            _btnRefresh = new Button
            {
                Text = "Refresh",
                Width = 64,
                Height = 26,
                Enabled = false,
                Margin = new Padding(0, 0, 6, 4)
            };
            _btnRefresh.Click += BtnRefresh_Click;

            _chkShowMicrosoft = new CheckBox
            {
                Text = "Microsoft's",
                AutoSize = true,
                Margin = new Padding(0, 5, 0, 4)
            };
            _chkShowMicrosoft.CheckedChanged += (s, e) => { RenderAssemblies(); KickLane(); };

            // Everything else that arrived in a solution: an ISV's app, or your own in a build that
            // is no longer the one on disk. Documenting one is a real thing to want - the only
            // environment you can reach is not always the one you develop in - but it is the
            // exception, so it is off by default and one click away.
            _chkShowManaged = new CheckBox
            {
                Text = "Managed",
                AutoSize = true,
                Margin = new Padding(12, 5, 0, 4)
            };
            _chkShowManaged.CheckedChanged += (s, e) => { RenderAssemblies(); KickLane(); };

            // No signature test settles every environment, and an ISV's app is not Microsoft's
            // and not yours either. Typing your own name is the answer that never needs one.
            var lblFilter = new Label
            {
                Text = "Filter:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 6, 4)
            };
            _txtFilter = new TextBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 0, 4)
            };
            _txtFilter.TextChanged += (s, e) => { RenderAssemblies(); KickLane(); };

            // Tri-state, and driven from code only: the user's click means "everything" or
            // "nothing", never the third thing the box shows when the list is partly ticked.
            _chkAllAssemblies = new CheckBox
            {
                Text = "All",
                AutoSize = true,
                AutoCheck = false,
                Enabled = false,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 6, 0)
            };
            _chkAllAssemblies.Click += (s, e) => CheckAllAssemblies(_chkAllAssemblies.CheckState != CheckState.Checked);

            _lblStatus = new StatusLabel
            {
                AutoSize = false,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SystemColors.GrayText,
                LeadColor = GlyphGreen,
                Margin = new Padding(0),
                Text = "Load the assemblies to start."
            };
            // The line is a run of counts cut short; the tip says each one out in full.
            new ControlTip(_lblStatus, () =>
            {
                var cut = ((StatusLabel)_lblStatus).CutShort;
                if (string.IsNullOrEmpty(_statusNote))
                {
                    return cut ? _lblStatus.Text : null;
                }

                return cut ? _lblStatus.Text + "\r\n\r\n" + _statusNote : _statusNote;
            });

            // Both on one wrapping row of their own: in a cell of the grid the button would set the
            // width of the whole first column and the filter box would start where it ends.
            var loadRow = Row(_btnLoadAssemblies, _btnRefresh, _chkShowMicrosoft, _chkShowManaged);
            leftToolbar.Controls.Add(loadRow, 0, 0);
            leftToolbar.SetColumnSpan(loadRow, 2);
            leftToolbar.Controls.Add(lblFilter, 0, 1);
            leftToolbar.Controls.Add(_txtFilter, 1, 1);
            leftToolbar.Controls.Add(_chkAllAssemblies, 0, 2);
            leftToolbar.Controls.Add(_lblStatus, 1, 2);

            // The mark for a row that was not there last time, on both lists. Sized to the row,
            // so it scales with the font rather than sitting as a 16px speck on a large display.
            // Seven tenths of the line: a badge beside the name rather than a letter of it.
            _newMark = DrawNewMark((int)Math.Round(_listFont.Height * 0.7), GlyphGreen);
            _profiledMark = DrawProfiledMark((int)Math.Round(_listFont.Height * 0.7), GlyphAmber);

            // Checked, not selected: a project that ships one assembly per plugin needs all of them
            // documented in one pass, so the list is a set rather than a pointer at one row.
            _lvAssemblies = new MarkedListView
            {
                Marks =
                {
                    new RowMark { Image = _newMark, Applies = item => _newAssemblies.Contains(((AssemblyInfo)item.Tag).Id) },
                    new RowMark { Image = _profiledMark, Applies = item => ProfiledSteps((AssemblyInfo)item.Tag).Count > 0 }
                },
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                CheckBoxes = true,
                HideSelection = false,
                Font = _listFont
            };
            // The Source cell is a roll-up, and three of its states are silences that look
            // alike: it says which one it is when asked. The name says what the row cannot.
            // The tip is what says "new since you last had this environment open", so a row
            // whose tip has shown has been told; ticking or selecting it says the same.
            new CellTips(_lvAssemblies).Shown += (item, column) =>
            {
                if (column == 0) Acknowledge(((AssemblyInfo)item.Tag).Id, _readAssemblies);
            };
            _lvAssemblies.ItemSelectionChanged += (s, e) =>
            {
                if (e.IsSelected && !_syncingSelection) Acknowledge(((AssemblyInfo)e.Item.Tag).Id, _readAssemblies);
            };
            // A new row scrolled out of sight still says so, at the edge it is past.
            TagNewRows((MarkedListView)_lvAssemblies);
            _lvAssemblies.Columns.Add("Assembly");
            // No column for isolation. Dataverse online forces the sandbox on everything that is
            // not Microsoft's, and the Microsoft switch hides the rows where that is not so, which
            // left a quarter of the pane reading "Sandbox" all the way down. The rare answer is
            // worth having, and the row's tooltip is where it now lives.
            _lvAssemblies.Columns.Add("Source");
            HugContent(_lvAssemblies);
            _lvAssemblies.ItemChecked += LvAssemblies_ItemChecked;

            _checkSettled = new Timer { Interval = 120 };
            _checkSettled.Tick += (s, e) =>
            {
                _checkSettled.Stop();
                var render = _settleRenders;
                _settleRenders = false;
                FetchNext(render);
                if (render) SaveMemory();
            };

            _previewSettled = new Timer { Interval = 120 };
            _previewSettled.Tick += (s, e) =>
            {
                _previewSettled.Stop();
                RenderPreview();
            };

            _fitSettled = new Timer { Interval = 120 };
            _fitSettled.Tick += (s, e) =>
            {
                _fitSettled.Stop();
                FitPanes();
            };

            _memorySettled = new Timer { Interval = 120 };
            _memorySettled.Tick += (s, e) =>
            {
                _memorySettled.Stop();
                SaveMemory();
            };

            _leftSplit.Panel1.Controls.Add(_lvAssemblies);
            _leftSplit.Panel1.Controls.Add(leftToolbar);

            _lvTypes = new MarkedListView
            {
                Marks =
                {
                    new RowMark { Image = _newMark, Applies = item => _newTypes.Contains(((PluginTypeInfo)item.Tag).Id) },
                    new RowMark { Image = _profiledMark, Applies = item => ((PluginTypeInfo)item.Tag).Steps.Any(s => s.IsProfiled) }
                },
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = true,
                CheckBoxes = true,
                HideSelection = false,
                Font = _listFont
            };
            // The name carries the namespace it was trimmed from and the file it was matched to;
            // the Source cell says what a Write would do there, and only that.
            new CellTips(_lvTypes).Shown += (item, column) =>
            {
                if (column == 0) Acknowledge(((PluginTypeInfo)item.Tag).Id, _readTypes);
            };
            TagNewRows((MarkedListView)_lvTypes);
            _lvTypes.Columns.Add("Plugin Class");
            _lvTypes.Columns.Add("Steps", -1, HorizontalAlignment.Right);
            _lvTypes.Columns.Add("Source");
            HugContent(_lvTypes);
            _lvTypes.ItemChecked += LvTypes_ItemChecked;
            _lvTypes.ItemSelectionChanged += LvTypes_ItemSelectionChanged;

            _leftSplit.Panel2.Controls.Add(_lvTypes);
            _mainSplit.Panel1.Controls.Add(_leftSplit);

            // ===== MIDDLE: source folder + what the scan found =====
            _rightSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel1
            };

            var sourceToolbar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 2,
                Padding = new Padding(5, 5, 5, 3)
            };
            sourceToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            sourceToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            sourceToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var lblFolder = new Label
            {
                Text = "Source folder:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 6, 4)
            };
            // A path is as long as it is, so the field takes whatever the pane can spare rather
            // than a fixed 400px that clipped the Browse button off the edge when docked narrow.
            _txtFolder = new TextBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 4)
            };
            _txtFolder.TextChanged += (s, e) =>
            {
                UpdateButtonState();
                RequestFit();
                _scanSettled.Stop();
                _scanSettled.Start();
            };
            _btnBrowse = new Button
            {
                Text = "Browse...",
                Width = 80,
                Height = 24,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 0, 4)
            };
            _btnBrowse.Click += BtnBrowse_Click;

            _lblScanStatus = new Label
            {
                AutoSize = false,
                Dock = DockStyle.Fill,
                Height = 17,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0),
                Text = "Choose the folder your plugin source is in."
            };

            sourceToolbar.Controls.Add(lblFolder, 0, 0);
            sourceToolbar.Controls.Add(_txtFolder, 1, 0);
            sourceToolbar.Controls.Add(_btnBrowse, 2, 0);
            sourceToolbar.Controls.Add(_lblScanStatus, 0, 1);
            sourceToolbar.SetColumnSpan(_lblScanStatus, 3);

            _scanSettled = new Timer { Interval = 500 };
            _scanSettled.Tick += (s, e) =>
            {
                _scanSettled.Stop();
                StartScan();
                // The folder is the third thing worth carrying to the next session, and this
                // is the one place it settles.
                SaveMemory();
            };

            // No checkboxes: nothing here is picked for an operation, it is the scan's ledger.
            // Selection echoes into the class list and back so the two read as one thing.
            _lvSource = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                Font = _listFont
            };
            // The path is not repeated while it is in plain sight; the State cell says what a
            // Write would do there, and only that.
            new CellTips(_lvSource);
            _lvSource.Columns.Add("Local source");
            _lvSource.Columns.Add("State");
            HugContent(_lvSource);
            _lvSource.ItemSelectionChanged += LvSource_ItemSelectionChanged;

            _rightSplit.Panel1.Controls.Add(_lvSource);
            _rightSplit.Panel1.Controls.Add(sourceToolbar);

            // ===== RIGHT: the write toolbar, above both the source column and the preview =====
            // Not inside the collapsible pane: Write to Files is the tool's primary action and
            // has to survive the preview being put away. Only the code view collapses.
            _toolbar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 3,
                Padding = new Padding(5, 5, 5, 5)
            };
            _toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var lblOutput = new Label
            {
                Text = "Write:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 6, 4)
            };
            // The scan's staleness marks are about the mode that is selected, so a mode switch
            // re-renders them along with everything UpdateButtonState already covered.
            _rbAttributes = new RadioButton { Text = "Xrm Tools attributes", AutoSize = true, Checked = true, Margin = new Padding(0, 0, 16, 0) };
            _rbAttributes.CheckedChanged += (s, e) =>
            {
                if (_restoringMode)
                {
                    return;
                }

                // Chosen by hand now: the note about the files having chosen it is over, and a
                // later scan of this folder must not choose again over the person.
                _modeNote = null;
                _modeReadFrom = _txtFolder.Text.Trim();
                RenderScan();
                SaveMemory();
            };
            _rbComment = new RadioButton { Text = "Readable summary comment", AutoSize = true, Margin = new Padding(0) };

            // Puts the code view away and hands its width to the source column, for the sessions
            // that are about auditing the marks rather than reading what would be written. In the
            // toolbar's right corner, above the pane it toggles.
            // No Anchor on either button: inside the flow row an anchor across the flow
            // direction makes the layout wrap, and the row itself is what hugs the right edge.
            _btnPreviewToggle = new Button
            {
                Text = "Preview ▸",
                Width = 78,
                Height = 24,
                Margin = new Padding(6, 0, 0, 4)
            };
            _btnPreviewToggle.Click += (s, e) =>
            {
                var hide = !_rightSplit.Panel2Collapsed;
                _rightSplit.Panel2Collapsed = hide;
                _btnPreviewToggle.Text = hide ? "◂ Preview" : "Preview ▸";
                RequestFit();
            };

            // The dagger: experimental settings, experiments running as opt-ins until they
            // earn being the default. A menu rather than a dialog, because each one is a
            // single check and the button should cost one click to inspect. The glyph is
            // plain text, not emoji, so it draws in the toolbar's own font and colour.
            _btnExperimental = new Button
            {
                Text = "†",
                Width = 30,
                Height = 24,
                Margin = new Padding(12, 0, 0, 4),
                Font = _daggerFont
            };

            var miAllColumnsExcept = new ToolStripMenuItem("Say near-complete column lists as \"(all columns except: ...)\"")
            {
                CheckOnClick = true,
                Checked = _experimental.AllColumnsExcept,
                ToolTipText = "Comment mode only. An image or filter covering nearly every column of its table\r\n"
                              + "is written as the handful it leaves out, measured against the table's columns today."
            };
            miAllColumnsExcept.CheckedChanged += (s, e) =>
            {
                _experimental.AllColumnsExcept = miAllColumnsExcept.Checked;
                try
                {
                    SettingsManager.Instance.Save(typeof(PluginStepCodegenControl), _experimental);
                }
                catch (Exception)
                {
                    // The switch has already flipped and the render below honours it. A
                    // settings file that cannot be written costs the choice next session,
                    // which is not worth interrupting this one over.
                }

                // Staleness and the preview are both questions about the output, so this
                // re-renders exactly the way a mode switch does.
                RenderScan();
            };

            // Check marks draw in the image margin, so hiding it without opening the check
            // margin would leave a toggle that flips with nothing to show for it.
            _experimentalMenu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
            _experimentalMenu.Items.Add(new ToolStripMenuItem("Experimental") { Enabled = false });
            _experimentalMenu.Items.Add(new ToolStripSeparator());
            _experimentalMenu.Items.Add(miAllColumnsExcept);
            _btnExperimental.Click += (s, e) => _experimentalMenu.Show(_btnExperimental, new Point(0, _btnExperimental.Height));

            // The one button here that is about who made the tool rather than about the classes
            // in it, and the mark says so before the word is read, so it is the organisation's
            // mark and not this tool's. The same word in the same corner in every Comentality tool.
            _houseMark = HouseMark();
            _btnAbout = new Button
            {
                Text = "About",
                Image = _houseMark,
                ImageAlign = ContentAlignment.MiddleLeft,
                TextImageRelation = TextImageRelation.ImageBeforeText,
                Width = 74,
                Height = 24,
                Margin = new Padding(6, 0, 0, 4)
            };
            _btnAbout.Click += (s, e) => ShowAboutDialog();
            _aboutTip = new ToolTip();
            _aboutTip.SetToolTip(_btnAbout, "What this is, which build you have, and where to say it is wrong.");

            var modeRow = Row(_rbAttributes, _rbComment);
            modeRow.Margin = new Padding(0, 0, 0, 4);
            var cornerRow = Row(_btnExperimental, _btnPreviewToggle, _btnAbout);
            cornerRow.Dock = DockStyle.None;
            cornerRow.Anchor = AnchorStyles.Right;
            cornerRow.WrapContents = false;
            _toolbar.Controls.Add(lblOutput, 0, 0);
            _toolbar.Controls.Add(modeRow, 1, 0);
            _toolbar.Controls.Add(cornerRow, 2, 0);

            _btnWrite = new Button { Text = "Write to Files", Width = 110, Height = 26, Enabled = false, Margin = new Padding(0, 0, 6, 0) };
            _btnWrite.Click += BtnWrite_Click;
            _btnCreateDefinitions = new Button { Text = "Create Attribute Definitions File", Width = 210, Height = 26, Enabled = false, Margin = new Padding(0) };
            _btnCreateDefinitions.Click += BtnCreateDefinitions_Click;

            // Only shows itself when the scan has found an ambiguity, because "both" is not a
            // choice anybody should be offered while there is nothing it would apply to. Writing
            // to every declaring file is safe for the partial-class case the ambiguity usually is:
            // the splice replaces this tool's own attributes and touches nothing else.
            _chkWriteAmbiguous = new CheckBox
            {
                Text = "Write to both files when ambiguous",
                AutoSize = true,
                Visible = false,
                // The ambiguity's own amber, so the checkbox reads as belonging to the ⚠ rows -
                // darkened a step, because the lists' amber sits on white and this sits on the
                // toolbar's grey, where the same value falls just short of a 4.5:1 contrast.
                ForeColor = Color.FromArgb(138, 92, 0),
                Margin = new Padding(12, 5, 0, 0)
            };
            _chkWriteAmbiguous.CheckedChanged += (s, e) => UpdateButtonState();

            var buttonRow = Row(_btnWrite, _btnCreateDefinitions, _chkWriteAmbiguous);
            _toolbar.Controls.Add(buttonRow, 0, 1);
            _toolbar.SetColumnSpan(buttonRow, 3);

            // A disabled button gives no reason, and the only status line the tool had is in the
            // other pane counting assemblies. This one answers for the two buttons above it.
            _lblWriteHint = new Label
            {
                AutoSize = false,
                Dock = DockStyle.Fill,
                Height = 17,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 3, 0, 0)
            };
            _toolbar.Controls.Add(_lblWriteHint, 0, 2);
            _toolbar.SetColumnSpan(_lblWriteHint, 3);

            _txtPreview = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ScrollBars = RichTextBoxScrollBars.Both,
                WordWrap = false,
                ReadOnly = true,
                // The attribute definitions file carries documentation URLs, and a RichTextBox
                // left to itself would underline them in its own blue over the colouring.
                DetectUrls = false,
                BackColor = Color.White,
                Font = _codeFont
            };
            // Clear and then the new text: two changes, one fit, since RequestFit waits for both.
            _txtPreview.TextChanged += (s, e) =>
            {
                _previewChanged = true;
                RequestFit();
            };

            _rightSplit.Panel2.Controls.Add(_txtPreview);
            _mainSplit.Panel2.Controls.Add(_rightSplit);
            _mainSplit.Panel2.Controls.Add(_toolbar);

            EnableDoubleBuffer(_lvAssemblies);
            EnableDoubleBuffer(_lvTypes);
            EnableDoubleBuffer(_lvSource);

            // Moving only fires for a hand on the splitter; Moved also fires for every fit and
            // for the container's own adjustments on a resize, none of which are a choice.
            _mainSplit.SplitterMoving += (s, e) => _draggingLeft = true;
            _mainSplit.SplitterMoved += (s, e) =>
            {
                if (!_draggingLeft) return;
                _draggingLeft = false;
                var distance = _mainSplit.SplitterDistance;
                _leftPin = distance < _leftNatural ? distance : int.MaxValue;
                RequestFit();
            };
            _rightSplit.SplitterMoving += (s, e) => _draggingSource = true;
            _rightSplit.SplitterMoved += (s, e) =>
            {
                if (!_draggingSource) return;
                _draggingSource = false;
                // Narrowing the source column widens the preview, and past its longest line
                // that is width with nothing in it, so the drag stops where the preview is full.
                var distance = Math.Max(_rightSplit.SplitterDistance,
                    _rightSplit.Width - _rightSplit.SplitterWidth - _previewNatural);
                _sourcePin = distance < _sourceNatural ? distance : int.MaxValue;
                RequestFit();
            };

            Controls.Add(_mainSplit);
            ResumeLayout(false);
        }

        /// <summary>
        /// The box the About button opens, and what XrmToolBox calls from its own menu. Nothing
        /// here is redistributed from anybody else, so the box has no licence notices to offer.
        /// </summary>
        public void ShowAboutDialog()
        {
            AboutBox.Show(this, ToolAbout.FromPlugin(typeof(PluginStepCodegenPlugin), "plugin-step-codegen",
                "https://github.com/comentality/xrm-plugin-step-codegen"));
        }

        private static Image HouseMark()
        {
            // The stream behind an Image has to outlive it, so the bitmap is copied off it and
            // the stream let go here rather than kept open for the life of the window.
            using (var stream = typeof(PluginStepCodegenControl).Assembly
                .GetManifestResourceStream("PluginStepCodegen.About.comentality-16.png"))
            {
                if (stream == null) return null;

                using (var loaded = new Bitmap(stream))
                {
                    return new Bitmap(loaded);
                }
            }
        }

        /// <summary>
        /// Gives a list the "↓ 1 new" tag for its new rows out of sight. The new mark is the
        /// first of its marks, in the mark's own green.
        /// </summary>
        private static void TagNewRows(MarkedListView list)
        {
            list.TagMark = list.Marks[0];
            list.TagWord = "new";
            list.TagColor = GlyphGreen;
        }

        /// <summary>
        /// A grouped ListView repainted straight to the screen drops rows after a large resize -
        /// which is exactly what collapsing the output pane is. Double buffering is the standard
        /// cure, and the property is non-public for no reason anybody remembers.
        /// </summary>
        private static void EnableDoubleBuffer(ListView list)
        {
            typeof(ListView)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(list, true, null);
        }

        /// <summary>
        /// A row of controls that wraps rather than clips: "Create Attribute Definitions File" is
        /// wide enough that the pair does not fit on one line once the tool is docked narrow, and a
        /// button that falls to a second line beats one cut in half.
        /// </summary>
        private static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0)
            };
            row.Controls.AddRange(controls);
            return row;
        }

        /// <summary>
        /// XrmToolBox builds a fresh control each time the tool is opened and disposes it when the
        /// tab is closed, but nothing here belongs to a container, so nothing here goes with it:
        /// the two timers would keep ticking against a dead control, and the fonts are handles the
        /// controls they were handed to never owned.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_checkSettled != null) _checkSettled.Dispose();
                if (_previewSettled != null) _previewSettled.Dispose();
                if (_memorySettled != null) _memorySettled.Dispose();
                if (_fitSettled != null) _fitSettled.Dispose();
                if (_scanSettled != null) _scanSettled.Dispose();
                // A scan in flight checks the generation on arrival; bumping it here is what
                // turns "the control is going away" into "that result is nobody's".
                _scanGeneration++;
                // The survey's chunk lands through a continuation of its own rather than
                // WorkAsync, and its later round trips are worth calling off with the tab.
                if (_surveyCancel != null) _surveyCancel.Cancel();
            }

            base.Dispose(disposing);

            // After the controls that were drawing with them are gone.
            if (disposing)
            {
                _listFont.Dispose();
                _codeFont.Dispose();
                if (_newMark != null) _newMark.Dispose();
                if (_profiledMark != null) _profiledMark.Dispose();
                if (_houseMark != null) _houseMark.Dispose();
                if (_aboutTip != null) _aboutTip.Dispose();
                _daggerFont.Dispose();
                // A ContextMenuStrip belongs to no Controls collection, so nothing else frees it.
                if (_experimentalMenu != null) _experimentalMenu.Dispose();
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            LaySplitters();
            RestoreFolderAndMode();
            RenderPreview();
            // Fit now rather than a tick later, or the opening distances flash first.
            FitPanes();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (_mainSplit == null) return;
            if (!_splittersLaid) LaySplitters();
            // The panes share the window by what they hold, so a different window is a new share.
            if (_splittersLaid) RequestFit();
        }

        /// <summary>
        /// Panel sizes are validated against the container's *current* size, and during
        /// InitializeComponent that is still the 150x100 default a SplitContainer starts at: a
        /// distance set there is silently shrunk to fit and a min size set there throws outright.
        /// Both have to wait until the tool has been handed its real size, which is Load unless
        /// XrmToolBox builds the tab while it is still hidden - hence the retry from OnSizeChanged.
        /// </summary>
        private void LaySplitters()
        {
            // The distances are only where the panes open; FitPanes moves them to what the lists
            // and the preview hold as soon as there is anything to measure. A left pane narrower
            // than the load row's 420 wraps the row rather than clipping it.
            // The right side's minimum has to cover the other two panes at their own minimums, or
            // the inner splitter is never laid at all.
            _splittersLaid =
                LaySplit(_mainSplit, 250, 526, 420) &
                // Panel1 carries the toolbar as well as the list, so its minimum is that much
                // taller than the class list's below it.
                LaySplit(_leftSplit, 170, 90, (int)(_leftSplit.Height * 0.5)) &
                // The source column earns a fixed share and the preview takes everything else:
                // paths are short, generated code is wide.
                LaySplit(_rightSplit, 220, 302, 340);
        }

        private static bool LaySplit(SplitContainer split, int min1, int min2, int distance)
        {
            var span = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
            if (span < min1 + min2 + split.SplitterWidth) return false;

            split.Panel1MinSize = min1;
            split.Panel2MinSize = min2;
            split.SplitterDistance = Math.Min(Math.Max(distance, min1), span - min2 - split.SplitterWidth);
            return true;
        }

        /// <summary>Header text sits between the divider and a little padding either side.</summary>
        private const int HeaderPad = 12;

        /// <summary>A group heading starts indented and trails a rule; this is room for both.</summary>
        private const int GroupHeadingPad = 24;

        /// <summary>Below this the first column's text is all ellipsis, so the list scrolls instead.</summary>
        private const int FirstColumnFloor = 60;

        /// <summary>What the columns leave unused at the end of a list.</summary>
        private const int ColumnSlack = 4;

        /// <summary>
        /// A list's border, and its vertical scrollbar whether it is showing yet or not: reserved
        /// up front, the scrollbar arriving with the twentieth row does not push a path into an
        /// ellipsis or the list into scrolling sideways.
        /// </summary>
        private static int ListChrome
        {
            get { return 4 + ColumnSlack + SystemInformation.VerticalScrollBarWidth; }
        }

        /// <summary>
        /// The RichTextBox's border, its vertical scrollbar, and the few pixels of margin it keeps
        /// either side of the text, so the longest line does not summon a horizontal scrollbar.
        /// </summary>
        private static int PreviewChrome
        {
            get { return 4 + SystemInformation.VerticalScrollBarWidth + 8; }
        }

        /// <summary>
        /// Columns as wide as their widest line and no wider. Every column but the first is
        /// exactly its content; the first - the assembly, the class, the local path, the ones
        /// that run long - takes what the list has left, up to its own content and never past it.
        /// A divider dragged by hand stops at the same line.
        /// </summary>
        private void HugContent(ListView list)
        {
            // After the resize rather than inside it: a list without groups settles its scrollbar
            // once its own resize is done, from the columns it had going in, and a sideways
            // scrollbar is left showing beside columns that fit.
            list.ClientSizeChanged += (s, e) =>
            {
                if (!list.IsHandleCreated) return;
                list.BeginInvoke((Action)(() =>
                {
                    if (!list.IsDisposed) SpreadColumns(list);
                }));
            };
            list.ColumnWidthChanging += (s, e) =>
            {
                int[] naturals;
                if (!_columnNaturals.TryGetValue(list, out naturals) || e.ColumnIndex >= naturals.Length) return;

                var natural = naturals[e.ColumnIndex];
                if (e.NewWidth <= natural) return;

                e.Cancel = true;
                // A cancelled move leaves the divider at the last one allowed, which a quick drag
                // leaves short of the line; this puts it on the line.
                var column = list.Columns[e.ColumnIndex];
                if (column.Width < natural)
                {
                    list.BeginInvoke((Action)(() =>
                    {
                        if (!list.IsDisposed) column.Width = natural;
                    }));
                }
            };
            // Cancelling above does not hold on its own: the header still applies the width the
            // divider was released at. This is what actually keeps the column on the line.
            list.ColumnWidthChanged += (s, e) =>
            {
                int[] naturals;
                if (!_columnNaturals.TryGetValue(list, out naturals) || e.ColumnIndex >= naturals.Length) return;

                var column = list.Columns[e.ColumnIndex];
                if (column.Width > naturals[e.ColumnIndex]) column.Width = naturals[e.ColumnIndex];
            };
        }

        /// <summary>
        /// What each column needs for its widest cell or its header, whichever is wider, kept
        /// for <see cref="SpreadColumns"/>; and what the whole list needs to show them all
        /// without scrolling sideways. A group heading is a line of its own and counts too.
        /// </summary>
        private int MeasureList(ListView list)
        {
            var content = ContentOf(list);
            KeyValuePair<string, int> measured;
            if (_measuredContent.TryGetValue(list, out measured) && measured.Key == content)
            {
                return measured.Value;
            }

            var width = MeasureColumns(list);
            _measuredContent[list] = new KeyValuePair<string, int>(content, width);
            return width;
        }

        /// <summary>
        /// Every line the list shows, and which rows wear which mark, as one string: equal
        /// strings measure the same.
        /// </summary>
        private static string ContentOf(ListView list)
        {
            var sb = new StringBuilder();
            var marked = list as MarkedListView;
            foreach (ListViewGroup group in list.Groups)
            {
                sb.Append(group.Items.Count == 0 ? string.Empty : group.Header).Append('\u0001');
            }

            foreach (ListViewItem item in list.Items)
            {
                foreach (ListViewItem.ListViewSubItem cell in item.SubItems)
                {
                    sb.Append(cell.Text).Append('\u0002');
                }

                if (marked != null)
                {
                    foreach (var mark in marked.Marks)
                    {
                        sb.Append(mark.Applies != null && mark.Applies(item) ? '+' : '-');
                    }
                }

                sb.Append('\u0003');
            }

            return sb.ToString();
        }

        private int MeasureColumns(ListView list)
        {
            var naturals = new int[list.Columns.Count];
            // The autosize below raises ColumnWidthChanged, and held to the last measure a
            // column could never grow with its content.
            _columnNaturals.Remove(list);
            list.BeginUpdate();
            for (var i = 0; i < naturals.Length; i++)
            {
                list.AutoResizeColumn(i, ColumnHeaderAutoResizeStyle.ColumnContent);
                var content = list.Items.Count == 0 ? 0 : list.Columns[i].Width;
                var header = TextRenderer.MeasureText(list.Columns[i].Text, list.Font).Width + HeaderPad;
                naturals[i] = Math.Max(content, header);
            }

            // The marks are painted after the name, so the control's own measure leaves them out.
            var marked = list as MarkedListView;
            if (marked != null && naturals.Length > 0)
            {
                naturals[0] = Math.Max(naturals[0], marked.MarkedWidth());
            }

            _columnNaturals[list] = naturals;
            SpreadColumns(list);
            list.EndUpdate();

            var width = naturals.Sum();
            foreach (ListViewGroup group in list.Groups)
            {
                // An empty group draws nothing, heading included.
                if (group.Items.Count == 0) continue;
                width = Math.Max(width, TextRenderer.MeasureText(group.Header, list.Font).Width + GroupHeadingPad);
            }

            return width + ListChrome;
        }

        private void SpreadColumns(ListView list)
        {
            int[] naturals;
            if (!_columnNaturals.TryGetValue(list, out naturals) || naturals.Length != list.Columns.Count) return;

            var rest = 0;
            for (var i = 1; i < naturals.Length; i++)
            {
                rest += naturals[i];
            }

            var first =Math.Min(naturals[0], Math.Max(list.ClientSize.Width - ColumnSlack - rest, FirstColumnFloor));

            // Already laid out like this: setting the same widths again still repaints the list.
            var same = list.Columns[0].Width == first;
            for (var i = 1; same && i < naturals.Length; i++)
            {
                same = list.Columns[i].Width == naturals[i];
            }

            if (same) return;

            list.BeginUpdate();
            list.Columns[0].Width = first;
            for (var i = 1; i < naturals.Length; i++)
            {
                list.Columns[i].Width = naturals[i];
            }
            list.EndUpdate();
        }

        /// <summary>
        /// What the source folder row needs to show its whole path: the label, the path, and
        /// Browse. An empty or short path is given room for an ordinary one, so the box reads as
        /// a field to fill in rather than a sliver.
        /// </summary>
        private int MeasureFolderRow()
        {
            const string Typical = @"C:\Users\someone\source\repos\Plugins";
            var path = _txtFolder.Text.Trim();
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            var most = new Size(int.MaxValue, int.MaxValue);
            var label = TextRenderer.MeasureText("Source folder:", Font, most, flags).Width;
            var text = TextRenderer.MeasureText(path.Length > Typical.Length ? path : Typical, _txtFolder.Font, most, flags).Width;

            // Toolbar padding 5 + 5, label margin 6, box margin 6, the box's border and inner
            // margins, and a little slack so the caret never clips the last letter.
            return 10 + label + 6 + text + 16 + 6 + _btnBrowse.Width;
        }

        /// <summary>The preview's longest line, and what the box around it adds.</summary>
        private int MeasurePreview()
        {
            // Consolas is monospaced, so the line with the most characters is the widest.
            var longest = string.Empty;
            foreach (var line in _txtPreview.Lines)
            {
                if (line.Length > longest.Length) longest = line;
            }

            return TextRenderer.MeasureText(longest, _codeFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + PreviewChrome;
        }

        /// <summary>
        /// Refits the panes once whatever is changing has stopped. One tick re-renders the lists
        /// and the preview in turn, and each asks; fitting once is plenty.
        /// </summary>
        private void RequestFit()
        {
            if (!_splittersLaid || IsDisposed) return;

            _fitSettled.Stop();
            _fitSettled.Start();
        }

        /// <summary>
        /// Sizes each pane to its widest line. The preview keeps that, or a third of the window
        /// if its longest line wants more; the assemblies and the source column - the long names
        /// and paths that are the reason the panes are fitted at all - share what is left, each
        /// getting its content if there is room and giving up width in proportion to how much it
        /// has above its minimum if there is not. Whatever is left after every pane has its
        /// content goes to the preview, where it is white space beside the code rather than a gap.
        /// </summary>
        private void FitPanes()
        {
            if (!_splittersLaid) return;

            _leftNatural = Math.Max(MeasureList(_lvAssemblies), MeasureList(_lvTypes));
            // The folder row counts as content too: before anything has loaded the list is empty,
            // and a column fitted to nothing left the path - the one thing to fill in first -
            // showing "C:\User".
            _sourceNatural = Math.Max(MeasureList(_lvSource), MeasureFolderRow());
            if (_previewChanged)
            {
                _previewChanged = false;
                _previewNatural = MeasurePreview();
            }

            var left = Math.Max(Math.Min(_leftNatural, _leftPin ?? int.MaxValue), _mainSplit.Panel1MinSize);
            var source = Math.Max(Math.Min(_sourceNatural, _sourcePin ?? int.MaxValue), _rightSplit.Panel1MinSize);

            var previewShown = !_rightSplit.Panel2Collapsed;
            var room = _mainSplit.Width - _mainSplit.SplitterWidth;
            if (previewShown)
            {
                room -= _rightSplit.SplitterWidth;
                room -= Math.Max(_rightSplit.Panel2MinSize, Math.Min(_previewNatural, room / 3));
            }

            // Until the assemblies are listed, the left lists have nothing to show and the source
            // folder is the thing to fill in, so the source column is served first and the left
            // pane gets what remains, down to its minimum.
            if (_lvAssemblies.Items.Count == 0 && !_leftPin.HasValue)
            {
                left = Math.Max(_mainSplit.Panel1MinSize, Math.Min(left, room - source));
            }

            var over = left + source - room;
            if (over > 0)
            {
                // A dragged pane gives nothing up. With both dragged the preview pays, down to
                // its minimum, and SetDistance holds the line there.
                var spareLeft = _leftPin.HasValue ? 0 : left - _mainSplit.Panel1MinSize;
                var spareSource = _sourcePin.HasValue ? 0 : source - _rightSplit.Panel1MinSize;
                if (spareLeft + spareSource <= over)
                {
                    left -= spareLeft;
                    source -= spareSource;
                }
                else
                {
                    var fromLeft = (int)((long)over * spareLeft / (spareLeft + spareSource));
                    left -= fromLeft;
                    source -= over - fromLeft;
                }
            }

            SetDistance(_mainSplit, left);
            // Collapsed, the source column is the whole of the right side and has no splitter;
            // the fit that follows the preview coming back sets it.
            if (previewShown) SetDistance(_rightSplit, source);

            // A list whose size did not change raises no resize, but its content may have.
            SpreadColumns(_lvAssemblies);
            SpreadColumns(_lvTypes);
            SpreadColumns(_lvSource);
        }

        /// <summary>The distance, kept inside what the panes' minimums allow, where the setter would throw.</summary>
        private static void SetDistance(SplitContainer split, int distance)
        {
            var span = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
            var most = span - split.Panel2MinSize - split.SplitterWidth;
            if (most < split.Panel1MinSize) return;

            distance = Math.Min(Math.Max(distance, split.Panel1MinSize), most);
            if (split.SplitterDistance != distance) split.SplitterDistance = distance;
        }

        private void BtnLoadAssemblies_Click(object sender, EventArgs e)
        {
            ExecuteMethod(LoadAssemblies);
        }

        /// <summary>
        /// Starts a new question, and says so: whatever is on its way belongs to the old one and
        /// its answer is nobody's when it lands. Returns the generation to check on arrival.
        /// </summary>
        private int StartFetch()
        {
            _typesInFlight.Clear();
            // The survey's chunk belongs to the old question too, and its later round trips are
            // called off rather than left to land on nobody. What failed or was called off was
            // about the old answer; this one gets asked afresh.
            if (_surveyCancel != null) _surveyCancel.Cancel();
            _surveyCancel = null;
            _surveyInFlight.Clear();
            _surveyFailed.Clear();
            _calledOff.Clear();
            _fetchTrouble = null;
            return ++_fetchGeneration;
        }

        private void LoadAssemblies()
        {
            var generation = StartFetch();
            _loadingAssemblies = true;
            UpdateButtonState();

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Loading plugin assemblies...",
                Work = (worker, args) => { args.Result = RegistrationQuery.GetAssemblies(Service); },
                PostWorkCallBack = result =>
                {
                    // The tab may have been closed while this was in the air, and on a slow link
                    // that is a window seconds wide rather than milliseconds. Rendering into a
                    // disposed ListView reaches for a handle that is not there any more.
                    if (IsDisposed || generation != _fetchGeneration)
                    {
                        return;
                    }

                    _loadingAssemblies = false;

                    if (result.Error != null)
                    {
                        _fetchTrouble = "The assemblies could not be read: " + result.Error.Message;
                        UpdateButtonState();
                        ShowErrorDialog(result.Error);
                        return;
                    }

                    _assemblies = (List<AssemblyInfo>)result.Result;
                    _typesByAssembly.Clear();
                    _steplessClassNames.Clear();
                    _columnsByEntity.Clear();
                    _checkedAssemblies.Clear();
                    _excludedTypes.Clear();
                    _loaded = true;
                    // The first load of an environment puts back what was ticked last time it
                    // was open; a later one in the same session is "start over", as it always was.
                    RestoreMemory();
                    RenderAssemblies();
                    // Not RenderTypes: ticks that came back from memory have their classes to fetch.
                    FetchNext();
                }
            });
        }

        // ===== Memory: what one opening of an environment carries to the next =====

        /// <summary>
        /// The environment, as a string safe to name a file after. The environment rather than
        /// the connection, because two connections to one org - two users, or one user twice -
        /// are looking at the same registrations and should share one memory of them. Null when
        /// there is no connection to name, which is every harness, and in that case nothing is
        /// saved anywhere: the settings folder is the real XrmToolBox's, whichever host this is.
        /// </summary>
        private string MemoryKey()
        {
            var detail = ConnectionDetail;
            if (detail == null)
            {
                return null;
            }

            var raw = !string.IsNullOrWhiteSpace(detail.EnvironmentId) ? detail.EnvironmentId
                : !string.IsNullOrWhiteSpace(detail.OrganizationUrlName) ? detail.OrganizationUrlName
                : detail.ConnectionId.HasValue ? detail.ConnectionId.Value.ToString()
                : null;
            if (raw == null)
            {
                return null;
            }

            var safe = new StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                safe.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }

            return safe.ToString();
        }

        /// <summary>
        /// The settings name the environment's memory is filed under. XrmToolBox puts it after
        /// the tool's own name and an underscore: PluginStepCodegen_memory-{environment}.xml,
        /// beside the PluginStepCodegen.xml the experimental switches live in.
        /// </summary>
        private static string MemoryName(string key)
        {
            return "memory-" + key;
        }

        /// <summary>
        /// Run when a fresh assembly list has landed and the ticks have been cleared. On the
        /// first load of an environment this reads its memory, puts the ticks and the folder
        /// back, and takes the snapshot everything "new" is judged against; on every load it
        /// works out which assemblies are news and writes today's list down.
        /// </summary>
        private void RestoreMemory()
        {
            var key = MemoryKey();
            if (key == null)
            {
                _memoryKey = null;
                _rememberedAssemblies = _rememberedFetched = _rememberedTypes = null;
                _rememberedUnreadAssemblies = _rememberedUnreadTypes = null;
                _newAssemblies.Clear();
                _newTypes.Clear();
                return;
            }

            if (!string.Equals(key, _memoryKey, StringComparison.Ordinal))
            {
                _memoryKey = key;
                _newTypes.Clear();
                _readAssemblies.Clear();
                _readTypes.Clear();

                SessionMemory memory = null;
                try
                {
                    SettingsManager.Instance.TryLoad(typeof(PluginStepCodegenControl), out memory, MemoryName(key));
                }
                catch (Exception)
                {
                    // A memory that cannot be read is a first visit, which is what an
                    // environment with no memory gets anyway.
                }

                if (memory == null)
                {
                    // No file: nothing to put back, and nothing to call new against.
                    _rememberedAssemblies = _rememberedFetched = _rememberedTypes = null;
                    _rememberedUnreadAssemblies = _rememberedUnreadTypes = null;
                }
                else
                {
                    _rememberedAssemblies = new HashSet<Guid>(memory.SeenAssemblies ?? new List<Guid>());
                    _rememberedFetched = new HashSet<Guid>(memory.FetchedAssemblies ?? new List<Guid>());
                    _rememberedTypes = new HashSet<Guid>(memory.SeenTypes ?? new List<Guid>());
                    _rememberedUnreadAssemblies = new HashSet<Guid>(memory.UnreadAssemblies ?? new List<Guid>());
                    _rememberedUnreadTypes = new HashSet<Guid>(memory.UnreadTypes ?? new List<Guid>());

                    // Only ids the environment still lists. An assembly that went away since
                    // is not ticked back into a list it is not on.
                    var alive = new HashSet<Guid>(_assemblies.Select(a => a.Id));
                    foreach (var id in memory.CheckedAssemblies ?? new List<Guid>())
                    {
                        if (alive.Contains(id))
                        {
                            _checkedAssemblies.Add(id);
                        }
                    }

                    foreach (var id in memory.ExcludedTypes ?? new List<Guid>())
                    {
                        _excludedTypes.Add(id);
                    }

                    if (!string.Equals(key, _openedKey, StringComparison.Ordinal))
                    {
                        PutBackFolderAndMode(memory);
                    }
                }
            }

            MarkNewAssemblies();
            SaveMemory();
        }

        /// <summary>
        /// The environment whose folder and mode were put back when the tool learnt its
        /// connection, so the first Load does not put them back a second time over whatever
        /// was chosen in between.
        /// </summary>
        private string _openedKey;

        /// <summary>
        /// Puts the folder and the mode back as soon as the connection is known, so the empty
        /// view before Load already shows the folder to work in and the mode the next Write
        /// would use. The ticks wait for Load: they need the assembly list to mean anything.
        /// </summary>
        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName = "", object parameter = null)
        {
            base.UpdateConnection(newService, detail, actionName, parameter);
            // Before the handle exists the folder scan has nothing to report to; OnLoad asks again.
            if (IsHandleCreated) RestoreFolderAndMode();
        }

        private void RestoreFolderAndMode()
        {
            var key = MemoryKey();
            if (key == null || string.Equals(key, _openedKey, StringComparison.Ordinal))
            {
                return;
            }

            _openedKey = key;
            SessionMemory memory = null;
            try
            {
                SettingsManager.Instance.TryLoad(typeof(PluginStepCodegenControl), out memory, MemoryName(key));
            }
            catch (Exception)
            {
                // Unreadable is a first visit; Load will say the same.
            }

            if (memory != null)
            {
                PutBackFolderAndMode(memory);
                // Now rather than a tick later, or the path shows clipped first.
                FitPanes();
            }
        }

        private void PutBackFolderAndMode(SessionMemory memory)
        {
            // A folder already typed is this session's answer and outranks last session's.
            if (_txtFolder.Text.Trim().Length == 0 && !string.IsNullOrWhiteSpace(memory.Folder))
            {
                _txtFolder.Text = memory.Folder;
            }

            // A Write replaces the other mode's output, so opening on the wrong mode
            // and pressing it would turn every ticked file over to that mode.
            // A file from before the mode was remembered says nothing, and leaves the
            // radio as it is rather than guessing.
            if (memory.CommentMode.HasValue)
            {
                _restoringMode = true;
                try
                {
                    _rbComment.Checked = memory.CommentMode.Value;
                    _rbAttributes.Checked = !memory.CommentMode.Value;
                }
                finally
                {
                    _restoringMode = false;
                }

                // The handler was held off, so what follows from the mode - the preview
                // and the definitions button - is asked for here.
                UpdateButtonState();
            }
        }

        /// <summary>
        /// Somebody has seen that a row is new. Written down a beat later, with the rest of
        /// what a run of gestures changes; a row that was never new costs nothing.
        /// </summary>
        private void Acknowledge(Guid id, HashSet<Guid> read)
        {
            var isNew = read == _readAssemblies ? _newAssemblies.Contains(id) : _newTypes.Contains(id);
            if (!isNew || !read.Add(id))
            {
                return;
            }

            _memorySettled.Stop();
            _memorySettled.Start();
        }

        /// <summary>
        /// Which of the listed assemblies were not on the list last time. Against the snapshot,
        /// so a refresh mid-session that brings in a registration made since still marks it.
        /// </summary>
        private void MarkNewAssemblies()
        {
            _newAssemblies.Clear();
            if (_rememberedAssemblies == null)
            {
                return;
            }

            foreach (var assembly in _assemblies)
            {
                if (!_rememberedAssemblies.Contains(assembly.Id) || _rememberedUnreadAssemblies.Contains(assembly.Id))
                {
                    _newAssemblies.Add(assembly.Id);
                }
            }
        }

        /// <summary>
        /// Which of a batch of classes were not seen last time. A class is only news against an
        /// assembly whose classes were looked at before, or one that is itself news: in an
        /// assembly that was listed and never ticked, every class is unseen and marking them all
        /// would say nothing.
        /// </summary>
        private void MarkNewTypes(IEnumerable<PluginTypeInfo> types)
        {
            if (_rememberedTypes == null)
            {
                return;
            }

            foreach (var type in types)
            {
                if ((!_rememberedTypes.Contains(type.Id)
                     && (_rememberedFetched.Contains(type.AssemblyId) || _newAssemblies.Contains(type.AssemblyId)))
                    || _rememberedUnreadTypes.Contains(type.Id))
                {
                    _newTypes.Add(type.Id);
                }
            }
        }

        /// <summary>
        /// Writes the environment's memory: the ticks and the folder as they are, and as seen
        /// everything listed or fetched today or remembered as such - what was fetched last
        /// session and not ticked this one stays known, or its classes would all read as new
        /// the next time it was ticked.
        /// </summary>
        private void SaveMemory()
        {
            if (_memoryKey == null)
            {
                return;
            }

            var alive = new HashSet<Guid>(_assemblies.Select(a => a.Id));
            var fetched = new HashSet<Guid>(_typesByAssembly.Keys);
            var types = new HashSet<Guid>(_typesByAssembly.Values.SelectMany(t => t).Select(t => t.Id));

            // Every new row is listed, so an assembly that went away has dropped out already.
            var unreadAssemblies = _newAssemblies.Where(id => !_readAssemblies.Contains(id)).ToList();
            var unreadTypes = new HashSet<Guid>(_newTypes.Where(id => !_readTypes.Contains(id)));
            if (_rememberedFetched != null)
            {
                fetched.UnionWith(_rememberedFetched.Where(alive.Contains));

                // An unread class this session fetched has been judged again above; one it did
                // not fetch is carried, because nothing this session says it was read or is gone.
                unreadTypes.UnionWith(_rememberedUnreadTypes.Where(id => !types.Contains(id) && !_readTypes.Contains(id)));
                types.UnionWith(_rememberedTypes);
            }

            var memory = new SessionMemory
            {
                Folder = _txtFolder.Text.Trim(),
                CommentMode = _rbComment.Checked,
                CheckedAssemblies = _checkedAssemblies.ToList(),
                ExcludedTypes = _excludedTypes.ToList(),
                SeenAssemblies = alive.ToList(),
                FetchedAssemblies = fetched.ToList(),
                SeenTypes = types.ToList(),
                UnreadAssemblies = unreadAssemblies,
                UnreadTypes = unreadTypes.ToList()
            };

            try
            {
                SettingsManager.Instance.Save(typeof(PluginStepCodegenControl), memory, MemoryName(_memoryKey));
            }
            catch (Exception)
            {
                // A memory that cannot be written costs the ticks next session, which is not
                // worth interrupting this one over.
            }
        }

        /// <summary>
        /// The mark after the name of a row that was not there last time: three short lines fanning up and to the right from a point low on
        /// the left, the way a "new" badge bursts. Lines rather than a filled star so it reads
        /// as a mark on the row rather than as an icon the row is about.
        /// </summary>
        private static Bitmap DrawNewMark(int size, Color color)
        {
            var bitmap = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bitmap))
            using (var pen = new Pen(color, Math.Max(1.2f, size / 8f)))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;

                // Fanning from the bottom-left corner to fill the box, so the mark is as tall
                // as the letters it follows rather than a speck in the middle of its cell.
                float cx = size * 0.1f, cy = size * 0.9f;
                float inner = size * 0.3f, outer = size * 0.88f;
                foreach (var degrees in new[] { -70, -40, -10 })
                {
                    var a = degrees * Math.PI / 180;
                    g.DrawLine(pen,
                        (float)(cx + inner * Math.Cos(a)), (float)(cy + inner * Math.Sin(a)),
                        (float)(cx + outer * Math.Cos(a)), (float)(cy + outer * Math.Sin(a)));
                }
            }

            return bitmap;
        }

        private const string NewNote = "New since you last had this environment open.";

        /// <summary>
        /// The mark after the name of a class with a step being profiled: a beetle seen from
        /// above - a round body split down the back, a head with two feelers, three legs a side - because
        /// a profiler is a debugger and a bug is what everybody draws for one. Amber, the colour
        /// of "worth a look" elsewhere in the tool, rather than red: nothing is wrong, somebody
        /// is debugging and may have forgotten to stop.
        /// </summary>
        private static Bitmap DrawProfiledMark(int size, Color color)
        {
            var bitmap = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bitmap))
            using (var fill = new SolidBrush(color))
            using (var leg = new Pen(color, Math.Max(1f, size / 14f)))
            using (var seam = new Pen(Color.White, Math.Max(1f, size / 12f)))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                leg.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                leg.EndCap = System.Drawing.Drawing2D.LineCap.Round;

                float s = size;
                // Legs and feelers first, so the body covers where they join it.
                foreach (var y in new[] { 0.42f, 0.62f, 0.82f })
                {
                    var slant = (y - 0.62f) * 0.5f;
                    g.DrawLine(leg, s * 0.5f, s * y, s * 0.06f, s * (y + slant));
                    g.DrawLine(leg, s * 0.5f, s * y, s * 0.94f, s * (y + slant));
                }

                g.DrawLine(leg, s * 0.42f, s * 0.14f, s * 0.26f, s * 0.0f);
                g.DrawLine(leg, s * 0.58f, s * 0.14f, s * 0.74f, s * 0.0f);
                g.FillEllipse(fill, s * 0.34f, s * 0.1f, s * 0.32f, s * 0.24f);
                g.FillEllipse(fill, s * 0.2f, s * 0.26f, s * 0.6f, s * 0.7f);
                g.DrawLine(seam, s * 0.5f, s * 0.34f, s * 0.5f, s * 0.9f);
            }

            return bitmap;
        }

        /// <summary>The steps of an assembly's fetched classes that are being profiled.</summary>
        private List<PluginStepInfo> ProfiledSteps(AssemblyInfo assembly)
        {
            List<PluginTypeInfo> types;
            return _typesByAssembly.TryGetValue(assembly.Id, out types)
                ? types.SelectMany(t => t.Steps).Where(s => s.IsProfiled).ToList()
                : new List<PluginStepInfo>();
        }

        /// <summary>
        /// The tooltip line for a class or assembly with steps being profiled: which ones, that
        /// what is written does not change, and where to stop it.
        /// </summary>
        private static string ProfiledNote(IList<PluginStepInfo> steps)
        {
            if (steps.Count == 0)
            {
                return string.Empty;
            }

            var which = string.Join(", ", steps.Select(s => s.HasEntity ? s.MessageName + " of " + s.PrimaryEntityName : s.MessageName));
            return "\r\nBeing profiled in the Plugin Registration Tool: " + which + "."
                   + "\r\nDocumented as registered. Stop profiling there when you are done.";
        }

        private void BtnRefresh_Click(object sender, EventArgs e)
        {
            ExecuteMethod(RefreshRegistrations);
        }

        /// <summary>
        /// The same fetches as a load, minus the forgetting: ticked assemblies, excluded classes,
        /// the filter and the folder all stand, and only what the environment says is reread. Ids
        /// are stable across a plugin re-registration from the IDE, which is the loop this exists
        /// for; an assembly that genuinely went away drops out of the ticked set silently.
        /// </summary>
        private void RefreshRegistrations()
        {
            // Refresh is exactly "throw away what you have and ask again", so it supersedes a
            // fetch that is still out rather than waiting behind it: the generation goes up here,
            // and whatever was in the air lands on nobody.
            var generation = StartFetch();
            _loadingAssemblies = true;
            UpdateButtonState();

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Refreshing plugin assemblies...",
                Work = (worker, args) => { args.Result = RegistrationQuery.GetAssemblies(Service); },
                PostWorkCallBack = result =>
                {
                    if (IsDisposed || generation != _fetchGeneration)
                    {
                        return;
                    }

                    _loadingAssemblies = false;

                    if (result.Error != null)
                    {
                        _fetchTrouble = "The assemblies could not be read: " + result.Error.Message;
                        UpdateButtonState();
                        ShowErrorDialog(result.Error);
                        return;
                    }

                    _assemblies = (List<AssemblyInfo>)result.Result;
                    var alive = new HashSet<Guid>(_assemblies.Select(a => a.Id));
                    _checkedAssemblies.RemoveWhere(id => !alive.Contains(id));
                    _typesByAssembly.Clear();
                    _steplessClassNames.Clear();
                    // Columns move with the registrations - refresh is pressed after changing
                    // things in the IDE, and a new column is exactly such a change.
                    _columnsByEntity.Clear();
                    // A registration made since the tab was opened is as much news as one made
                    // since last session, and this is the press that brings it in.
                    MarkNewAssemblies();
                    RenderAssemblies();
                    FetchNext();
                    SaveMemory();
                }
            });
        }

        /// <summary>
        /// Fills the list from what was loaded. What is left by default is the unmanaged
        /// registrations - a plugin somebody is in the middle of writing, which is what this tool is
        /// for. An environment carries dozens of Microsoft's assemblies and however many an ISV
        /// installed, and neither has source in anybody's folder, so both are held back with the
        /// count on the switch that brings them back rather than the list quietly being short.
        ///
        /// The two switches govern disjoint sets, which is why the tests are asked in this order
        /// rather than chained: every one of Microsoft's is managed too, and if both applied to the
        /// same row then ticking "Microsoft's" while Managed was off would show nothing at all and
        /// the switch would look broken.
        /// </summary>
        private void RenderAssemblies()
        {
            // A switch that is off is the only place a new row behind it can be counted: the
            // status line counts the rows on screen, and the edge tag the rows in the list.
            var microsoft = _assemblies.Where(a => a.IsMicrosoft).ToList();
            _chkShowMicrosoft.Text = SwitchText("Microsoft's", microsoft, _chkShowMicrosoft.Checked);

            var managed = _assemblies.Where(a => a.IsManaged && !a.IsMicrosoft).ToList();
            _chkShowManaged.Text = SwitchText("Managed", managed, _chkShowManaged.Checked);

            var filter = _txtFilter.Text.Trim();
            var visible = _assemblies
                .Where(a => a.IsMicrosoft
                    ? _chkShowMicrosoft.Checked
                    : _chkShowManaged.Checked || !a.IsManaged)
                .Where(a => filter.Length == 0
                            || (a.Name != null && a.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();

            // Hiding a ticked assembly does not untick it. A filter is typed a letter at a time,
            // and losing a selection to a keystroke would be unforgivable; its classes stay in the
            // list below under their own heading, and the status line counts what is out of sight.
            _rendering = true;
            _lvAssemblies.BeginUpdate();
            _lvAssemblies.Items.Clear();
            foreach (var assembly in visible)
            {
                var item = new ListViewItem(assembly.Name)
                {
                    Tag = assembly,
                    Checked = _checkedAssemblies.Contains(assembly.Id),
                    UseItemStyleForSubItems = false
                };
                item.SubItems[0].Tag = AssemblyTip(assembly);
                item.SubItems.Add(string.Empty);
                _lvAssemblies.Items.Add(item);
            }

            AnnotateAssemblies();

            _lvAssemblies.EndUpdate();
            _rendering = false;

            _chkAllAssemblies.Enabled = visible.Count > 0;
            UpdateStatus();
        }

        /// <summary>"Managed (3)", or "Managed (3 · 1 new)" while the switch hides a new row.</summary>
        private string SwitchText(string name, List<AssemblyInfo> rows, bool on)
        {
            if (rows.Count == 0)
            {
                return name;
            }

            var fresh = on ? 0 : rows.Count(a => _newAssemblies.Contains(a.Id));
            return name + " (" + rows.Count + (fresh == 0 ? string.Empty : " · " + fresh + " new") + ")";
        }

        private void LvAssemblies_ItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (_rendering)
            {
                return;
            }

            var assembly = (AssemblyInfo)e.Item.Tag;
            if (e.Item.Checked)
            {
                _checkedAssemblies.Add(assembly.Id);
                // Ticking again is how a called-off or failed fetch is asked for once more.
                _calledOff.Remove(assembly.Id);
                Acknowledge(assembly.Id, _readAssemblies);
            }
            else
            {
                _checkedAssemblies.Remove(assembly.Id);
            }

            // Whatever went wrong last was about a different set of ticks. Ticking is the
            // gesture that means "moving on", and a failure that outlived it would sit on the
            // status line in place of the counts for the rest of the session.
            _fetchTrouble = null;

            // The counts stay a beat behind until the types arrive; the tally of assemblies
            // does not have to.
            UpdateStatus();

            // Selecting rows and hitting space ticks them one at a time. Wait for the last one.
            _settleRenders = true;
            _checkSettled.Stop();
            _checkSettled.Start();
        }

        /// <summary>
        /// A filter or a switch has let rows onto the screen that the survey has not read. They
        /// go into its next pass, through the same wait a tick takes, so a tick made in the same
        /// moment is still the first thing asked for.
        /// </summary>
        private void KickLane()
        {
            _checkSettled.Stop();
            _checkSettled.Start();
        }

        private void CheckAllAssemblies(bool check)
        {
            _rendering = true;
            _lvAssemblies.BeginUpdate();
            foreach (ListViewItem item in _lvAssemblies.Items)
            {
                item.Checked = check;
                var id = ((AssemblyInfo)item.Tag).Id;
                if (check)
                {
                    _checkedAssemblies.Add(id);
                    _calledOff.Remove(id);
                    Acknowledge(id, _readAssemblies);
                }
                else
                {
                    _checkedAssemblies.Remove(id);
                }
            }

            _lvAssemblies.EndUpdate();
            _rendering = false;

            FetchNext();
            SaveMemory();
        }

        /// <summary>
        /// The one lane to the environment, and what goes down it next: the ticked assemblies
        /// first, then a chunk of the rows nobody ticked, then nothing. Called again whenever
        /// either lands, so the lane keeps moving until there is nothing left to ask.
        ///
        /// One question at a time. A box ticked while a fetch is out does not start a second one:
        /// what is already on the wire is invisible to the arithmetic below, so a second fetch
        /// would ask for those rows again - and ticking five assemblies one at a time on the link
        /// where that hurts would put the first one on the wire five times. Whatever accumulates
        /// meanwhile is picked up when the answer lands, which also makes it one round trip for
        /// the batch instead of one per tick. A survey chunk out at the time holds a tick back by
        /// that one chunk; if the ticked row is in it, its classes arrive with it.
        ///
        /// <paramref name="render"/> rebuilds the class list, which only a tick, a load or a
        /// landing ticked assembly calls for. Rebuilding it per survey chunk would throw away its
        /// scroll and selection every few seconds for rows it does not even show.
        /// </summary>
        private void FetchNext(bool render = true)
        {
            var surveying = false;
            if (_typesInFlight.Count == 0 && _surveyInFlight.Count == 0)
            {
                var missing = _checkedAssemblies
                    .Where(id => !_typesByAssembly.ContainsKey(id) && !_calledOff.Contains(id))
                    .ToList();
                if (missing.Count > 0)
                {
                    FetchTicked(missing);
                    return;
                }

                surveying = StartSurvey();
            }

            if (render)
            {
                RenderTypes();
            }

            // The rows the chunk asked for say so before the answer rather than after.
            if (surveying)
            {
                RenderScan();
            }
        }

        /// <summary>
        /// Fetches the ticked assemblies that have not been, in one round trip, behind
        /// XrmToolBox's panel: somebody asked for these, so they get the Cancel button and, if it
        /// goes wrong, a dialog.
        /// </summary>
        private void FetchTicked(List<Guid> missing)
        {
            var generation = _fetchGeneration;
            _fetchTrouble = null;
            foreach (var id in missing)
            {
                _typesInFlight.Add(id);
            }

            // Snapshotted here because the worker must not read a dictionary the UI thread owns.
            var knownEntities = new HashSet<string>(_columnsByEntity.Keys, StringComparer.OrdinalIgnoreCase);

            WorkAsync(new WorkAsyncInfo
            {
                Message = missing.Count == 1
                    ? "Loading registered steps..."
                    : "Loading registered steps from " + missing.Count + " assemblies...",
                // A query on the wire cannot be recalled, but the three round trips behind it can
                // be called off, and on a slow link those are most of the wait. Without this the
                // only way out of a fetch was closing the tab.
                IsCancelable = true,
                Work = (worker, args) =>
                {
                    var fetched = FetchTypes(Service, missing, knownEntities, () => worker.CancellationPending);
                    if (fetched == null)
                    {
                        args.Cancel = true;
                        return;
                    }

                    args.Result = fetched.Value;
                },
                PostWorkCallBack = result =>
                {
                    if (IsDisposed || generation != _fetchGeneration)
                    {
                        return;
                    }

                    foreach (var id in missing)
                    {
                        _typesInFlight.Remove(id);
                    }

                    // Neither of these records anything, so the assembly is exactly as unasked as
                    // it was: unticking and reticking asks again, which is the only way back from
                    // either of them. Until then neither lane asks for it, or the survey would
                    // quietly go on asking for what somebody just called off.
                    if (result.Cancelled)
                    {
                        _calledOff.UnionWith(missing);
                        _fetchTrouble = "Cancelled. Untick and tick again to ask once more.";
                        FetchNext();
                        return;
                    }

                    if (result.Error != null)
                    {
                        _calledOff.UnionWith(missing);
                        foreach (var id in missing)
                        {
                            _surveyFailed[id] = result.Error.Message;
                        }

                        _fetchTrouble = "The registered steps could not be read: " + result.Error.Message;
                        FetchNext();
                        ShowErrorDialog(result.Error);
                        return;
                    }

                    Record(missing, (KeyValuePair<TypeFetch, Dictionary<string, EntityColumnsInfo>>)result.Result);

                    // And whatever was ticked while this was on its way, then the survey. Ends in
                    // RenderTypes either way: with nothing left to ask for, that is all this does.
                    FetchNext();
                }
            });

            // The panes are now describing a list with an assembly missing from it, and have to
            // say so before the answer rather than after.
            RenderScan();
        }

        /// <summary>
        /// Sends the survey's next chunk down the lane, if it has one: silently, on a task of its
        /// own, with no panel, no Cancel and no dialog, because nobody asked for it. Load, Refresh
        /// and closing the tab call it off. Returns whether a chunk went out.
        /// </summary>
        private bool StartSurvey()
        {
            var chunk = SurveyTargets().Take(SurveyChunk).ToList();
            if (chunk.Count == 0)
            {
                return false;
            }

            var generation = _fetchGeneration;
            if (_surveyCancel == null)
            {
                _surveyCancel = new System.Threading.CancellationTokenSource();
            }

            var token = _surveyCancel.Token;
            foreach (var id in chunk)
            {
                _surveyInFlight.Add(id);
            }

            var knownEntities = new HashSet<string>(_columnsByEntity.Keys, StringComparer.OrdinalIgnoreCase);
            var service = Service;

            Task.Run(() => FetchTypes(service, chunk, knownEntities, () => token.IsCancellationRequested))
                .ContinueWith(t =>
                {
                    if (IsDisposed || !IsHandleCreated)
                    {
                        return;
                    }

                    try
                    {
                        BeginInvoke((Action)(() => SurveyLanded(generation, token, chunk, t)));
                    }
                    catch (InvalidOperationException)
                    {
                        // The handle went away between the check and the call: nobody to tell.
                    }
                });

            return true;
        }

        /// <summary>
        /// A survey chunk's answer, back on the UI thread. Checked in the order the stale-result
        /// guard needs: the control first, then the question it answers, and only then the sets
        /// it was counted in - which belong to whatever question is current now.
        /// </summary>
        private void SurveyLanded(int generation, System.Threading.CancellationToken token, List<Guid> chunk,
            Task<KeyValuePair<TypeFetch, Dictionary<string, EntityColumnsInfo>>?> answer)
        {
            if (IsDisposed || !IsHandleCreated || token.IsCancellationRequested || generation != _fetchGeneration)
            {
                return;
            }

            foreach (var id in chunk)
            {
                _surveyInFlight.Remove(id);
            }

            if (answer.IsFaulted)
            {
                var message = answer.Exception.GetBaseException().Message;
                foreach (var id in chunk)
                {
                    _surveyFailed[id] = message;
                }
            }
            else if (answer.Result.HasValue)
            {
                Record(chunk, answer.Result.Value);
            }

            // A ticked row rode along in this chunk, so the class list has its classes to show.
            // Otherwise nothing it lists has changed, and only the numbers beside it have.
            var ticked = chunk.Any(_checkedAssemblies.Contains);
            FetchNext(ticked);
            if (!ticked)
            {
                StartScan();
            }
        }

        /// <summary>
        /// What one fetch costs, on a worker: the four round trips for the assemblies' classes,
        /// steps and images, then the columns of any entity not seen yet. Null when stopped, which
        /// is never mistaken for an assembly with nothing in it: a stopped fetch records nothing.
        /// </summary>
        private static KeyValuePair<TypeFetch, Dictionary<string, EntityColumnsInfo>>? FetchTypes(
            IOrganizationService service, List<Guid> ids, HashSet<string> knownEntities, Func<bool> stopped)
        {
            var fetch = RegistrationQuery.GetPluginTypes(service, ids, stopped);
            if (stopped())
            {
                return null;
            }

            var entities = fetch.Types
                .SelectMany(t => t.Steps)
                .Select(s => s.PrimaryEntityName)
                .Where(e => !string.IsNullOrWhiteSpace(e)
                            && !string.Equals(e, "none", StringComparison.OrdinalIgnoreCase)
                            && !knownEntities.Contains(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // The columns are garnish on the comment, never worth failing the load over.
            // Nothing is recorded on a miss, so the next load simply asks again.
            // Fetched even while the experimental switch is off - one light request buys the
            // toggle working instantly on whatever is already loaded.
            // It is also the last round trip of the four, so somebody who has given up
            // by now should not pay for it.
            var columns = new Dictionary<string, EntityColumnsInfo>();
            if (!stopped())
            {
                try
                {
                    columns = RegistrationQuery.GetEntityColumns(service, entities);
                }
                catch
                {
                    columns = new Dictionary<string, EntityColumnsInfo>();
                }
            }

            if (stopped())
            {
                return null;
            }

            return new KeyValuePair<TypeFetch, Dictionary<string, EntityColumnsInfo>>(fetch, columns);
        }

        /// <summary>Files a landed fetch, from either lane, under the assemblies it asked for.</summary>
        private void Record(List<Guid> ids, KeyValuePair<TypeFetch, Dictionary<string, EntityColumnsInfo>> fetched)
        {
            foreach (var entry in fetched.Value)
            {
                _columnsByEntity[entry.Key] = entry.Value;
            }

            // Kept by name rather than by assembly: the folder is searched by class name
            // too, and which assembly a .cs file was compiled into is not knowable here.
            foreach (var name in fetched.Key.Stepless)
            {
                _steplessClassNames.Add(name);
            }

            var loaded = fetched.Key.Types.ToLookup(t => t.AssemblyId);

            // Every assembly asked for is recorded, including the ones that turned out to
            // have nothing registered, so unticking and reticking one does not ask again.
            foreach (var id in ids)
            {
                _typesByAssembly[id] = loaded[id].ToList();
                _surveyFailed.Remove(id);
            }

            // Judged as they land, against the snapshot, before they are written down.
            MarkNewTypes(fetched.Key.Types);
            SaveMemory();
        }

        /// <summary>
        /// Rebuilds the class list from the checked assemblies, one group per assembly, keeping
        /// whatever the user has already unticked.
        /// </summary>
        private void RenderTypes()
        {
            _rendering = true;
            _lvTypes.BeginUpdate();
            _lvTypes.Items.Clear();
            _lvTypes.Groups.Clear();

            foreach (var assembly in _assemblies.Where(a => _checkedAssemblies.Contains(a.Id)))
            {
                List<PluginTypeInfo> types;
                if (!_typesByAssembly.TryGetValue(assembly.Id, out types))
                {
                    continue;
                }

                if (types.Count == 0)
                {
                    // An empty group draws nothing at all, so the assembly would simply be
                    // missing. The status line counts these instead.
                    continue;
                }

                var group = new ListViewGroup(assembly.Name);
                _lvTypes.Groups.Add(group);

                foreach (var type in types)
                {
                    var item = new ListViewItem(type.ClassName, group)
                    {
                        Tag = type,
                        Checked = !_excludedTypes.Contains(type.Id),
                        ToolTipText = type.TypeName,
                        // The source glyph carries its own colour without taking the row with it.
                        UseItemStyleForSubItems = false
                    };
                    item.SubItems.Add(type.Steps.Count.ToString());
                    item.SubItems.Add(string.Empty);
                    _lvTypes.Items.Add(item);
                }
            }

            _lvTypes.EndUpdate();
            _rendering = false;
            RequestFit();

            UpdateButtonState();
            StartScan();
        }

        private void LvTypes_ItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (_rendering)
            {
                return;
            }

            var type = (PluginTypeInfo)e.Item.Tag;
            if (e.Item.Checked)
            {
                _excludedTypes.Remove(type.Id);
            }
            else
            {
                _excludedTypes.Add(type.Id);
            }

            UpdateButtonState();

            _memorySettled.Stop();
            _memorySettled.Start();
        }

        private void UpdateButtonState()
        {
            var hasChecked = _lvTypes.CheckedItems.Count > 0;
            var folder = _txtFolder.Text.Trim();

            // Read off the last answer rather than asking again. This runs on every keystroke in
            // the folder box, and against a share that is down each ask costs the window however
            // long the network takes to give up.
            var probed = folder.Length == 0
                         || string.Equals(_folderProbed, folder, StringComparison.OrdinalIgnoreCase);
            var hasFolder = probed && folder.Length > 0 && _folderThere;

            // Nothing is disabled while a WorkAsync runs: the panel XrmToolBox draws over the tool
            // is a small one in the middle, not a sheet over the whole tab, so every button below
            // is still live for however long the environment takes. On a fast link that hardly
            // matters. On a slow one, pressing Load again because the first press did not seem to
            // do anything costs a second full query whose answer clears everything ticked since
            // the first, and pressing Write twice puts two writers over the same files at once.
            _btnLoadAssemblies.Enabled = !_loadingAssemblies;
            _btnRefresh.Enabled = _loaded && !_loadingAssemblies;
            _btnWrite.Enabled = hasChecked && hasFolder && _folderBusy == null && !Outstanding;
            // A comment needs no attribute definitions to compile against.
            _btnCreateDefinitions.Enabled = hasFolder && _rbAttributes.Checked && _folderBusy == null;

            // A path is typed or pasted a character at a time and one wrong letter reads the same
            // as a right one, so the field says whether it landed rather than leaving the buttons
            // to go quiet for a reason nothing gives. Only once the folder has answered, though -
            // red while the question is still out would call every half-typed path wrong.
            _txtFolder.ForeColor = probed && folder.Length > 0 && !_folderThere
                ? Color.Firebrick
                : SystemColors.WindowText;
            _lblWriteHint.Text =
                _folderBusy ??
                (_loadingAssemblies ? "Waiting on the assembly list." :
                TickedLoading > 0 ? "Waiting on " + TickedLoading
                                    + (TickedLoading == 1 ? " assembly" : " assemblies") + " still loading." :
                folder.Length == 0 ? "Pick a source folder first." :
                !probed ? "Looking for that folder..." :
                !_folderThere ? "No folder at that path." :
                !hasChecked ? "Tick the classes to document." :
                WritePlan());

            UpdateStatus();

            // Whatever is ticked is what the preview shows, so nothing has to be asked for.
            _previewSettled.Stop();
            _previewSettled.Start();
        }

        /// <summary>
        /// Says what is about to be written, because with the classes grouped under dozens of
        /// assemblies the answer is no longer whatever happens to be on screen.
        /// </summary>
        private void UpdateStatus()
        {
            var shown = _lvAssemblies.Items.Count;
            var shownAndChecked = _lvAssemblies.Items.Cast<ListViewItem>().Count(i => i.Checked);
            var chosen = _checkedAssemblies.Count;

            // The box speaks for the rows on screen, so that filtering to your own name and
            // hitting All means all of yours, not all of everybody's.
            _chkAllAssemblies.CheckState =
                shown > 0 && shownAndChecked == shown ? CheckState.Checked :
                shownAndChecked == 0 ? CheckState.Unchecked : CheckState.Indeterminate;

            // A dialog is read once and dismissed. What is left on screen afterwards has to say
            // why the list is short, or an environment that could not be reached reads exactly
            // like an environment with nothing in it.
            _statusNote = null;
            ((StatusLabel)_lblStatus).Lead = null;
            if (_fetchTrouble != null)
            {
                _lblStatus.Text = _fetchTrouble;
                return;
            }

            if (_loadingAssemblies)
            {
                _lblStatus.Text = "Loading the assemblies...";
                return;
            }

            // Counted among the rows on screen, so the number is always the number of marked rows
            // a scroll would find. A new row behind a switch is counted once the switch is on.
            var fresh = _lvAssemblies.Items.Cast<ListViewItem>().Count(i => _newAssemblies.Contains(((AssemblyInfo)i.Tag).Id));

            // Green, as the new mark on the rows it counts. Drawn only while the line starts with it.
            ((StatusLabel)_lblStatus).Lead = fresh == 0 ? null : fresh + " new";

            // The survey's failures, among the rows on screen. Nobody was shown a dialog for
            // them, so this and the "?" in their cells are all that says so.
            var notRead = _lvAssemblies.Items.Cast<ListViewItem>().Count(i => _surveyFailed.ContainsKey(((AssemblyInfo)i.Tag).Id));
            var notReadNote = Counted(notRead, "assembly", "assemblies") + " could not be read. Tick one to try again.";

            if (chosen == 0)
            {
                var idle = new List<string>();
                if (fresh > 0)
                    idle.Add(Counted(fresh, "assembly is", "assemblies are") + " new since you last had this environment open.");
                if (notRead > 0)
                    idle.Add(notReadNote);
                _statusNote = idle.Count == 0 ? null : string.Join("\r\n", idle);
                // The new count first, where an ellipsis never reaches it.
                _lblStatus.Text =
                    _assemblies.Count == 0 ? "Load the assemblies to start." :
                    shown == 0 ? "Nothing matches." :
                    (fresh == 0 ? string.Empty : fresh + " new · ")
                    + "Tick the assemblies to document"
                    + (notRead == 0 ? string.Empty : " · " + notRead + " not read")
                    + (fresh == 0 && notRead == 0 ? "." : string.Empty);
                return;
            }

            var empty = _checkedAssemblies.Count(id =>
            {
                List<PluginTypeInfo> types;
                return _typesByAssembly.TryGetValue(id, out types) && types.Count == 0;
            });

            var hidden = chosen - shownAndChecked;

            // Among the classes listed, so every step counted is behind a mark a scroll would find.
            var profiled = _lvTypes.Items.Cast<ListViewItem>()
                .Sum(i => ((PluginTypeInfo)i.Tag).Steps.Count(s => s.IsProfiled));

            // The count of classes is a count of what has arrived, and says so while any of it is
            // still on its way: "3 assemblies · 5 of 5 classes" is a complete-sounding sentence
            // about a list with two assemblies missing from it.
            var notes = new List<string>
            {
                Counted(chosen, "assembly", "assemblies") + " ticked"
                + (hidden == 0 ? "." : ", " + hidden + " of them out of view behind the filter or the "
                                       + "Microsoft's and Managed switches."),
                _lvTypes.CheckedItems.Count + " of " + Counted(_lvTypes.Items.Count, "class", "classes")
                + " ticked to document."
            };
            var loading = TickedLoading;
            if (loading > 0)
                notes.Add(Counted(loading, "assembly is", "assemblies are") + " still loading, so the class count is not final.");
            if (fresh > 0)
                notes.Add(Counted(fresh, "assembly is", "assemblies are") + " new since you last had this environment open.");
            if (empty > 0)
                notes.Add(Counted(empty, "ticked assembly has", "ticked assemblies have") + " no steps registered, so nothing to document.");
            if (profiled > 0)
                notes.Add(Counted(profiled, "step is", "steps are") + " being profiled in the Plugin Registration Tool.");
            if (notRead > 0)
                notes.Add(notReadNote);
            _statusNote = string.Join("\r\n", notes);

            _lblStatus.Text = (fresh == 0 ? string.Empty : fresh + " new · ")
                + chosen + " assemblies · "
                + _lvTypes.CheckedItems.Count + " of " + _lvTypes.Items.Count + " classes"
                + (loading == 0 ? string.Empty : " · " + loading + " still loading")
                + (hidden == 0 ? string.Empty : " · " + hidden + " out of view")
                + (empty == 0 ? string.Empty : " · " + empty + " with no steps")
                + (profiled == 0 ? string.Empty : " · " + profiled + (profiled == 1 ? " step" : " steps") + " being profiled")
                + (notRead == 0 ? string.Empty : " · " + notRead + " not read");
        }

        /// <summary>"1 assembly is", "3 assemblies are": a count with the words that agree with it.</summary>
        private static string Counted(int n, string one, string many)
        {
            return n + " " + (n == 1 ? one : many);
        }

        /// <summary>
        /// A class carries one mode's output or the other's, never both: whichever mode is off
        /// returns an empty list, which tells <see cref="CodeFileWriter"/> to remove that
        /// mode's block. Two blocks would drift apart, and stale attributes are not harmless -
        /// Xrm Tools reads them back to register the assembly.
        /// </summary>
        private IEnumerable<string> Remarks(PluginTypeInfo type)
        {
            // Without the experimental switch the columns stay out of the call, and the comment
            // reads exactly as it did before the option existed.
            return _rbComment.Checked
                ? RemarksEmitter.Emit(type, _experimental.AllColumnsExcept ? _columnsByEntity : null)
                : new List<string>();
        }

        private IEnumerable<string> Attributes(PluginTypeInfo type)
        {
            return _rbAttributes.Checked ? AttributeEmitter.Emit(type) : new List<string>();
        }

        /// <summary>
        /// Where a matched file stands, or <see cref="CodeFileWriter.WriteState.Stale"/> when
        /// the output for the class cannot be composed at all.
        ///
        /// Composing is arithmetic over what the environment returned and is not expected to
        /// fail, but a mark is drawn for every class on every render, and one unlucky
        /// registration must not take the list, the roll-ups and the status line with it.
        /// Stale is the safe answer of the three: it is the one that sends somebody to press
        /// Write, and the write reports what happened per class and by name.
        /// </summary>
        private CodeFileWriter.WriteState StateOf(PluginTypeInfo type, string code)
        {
            try
            {
                return CodeFileWriter.StateOf(code, type.ClassName, Remarks(type), Attributes(type));
            }
            catch (Exception)
            {
                return CodeFileWriter.WriteState.Stale;
            }
        }

        /// <summary>
        /// An emitted block as a list, or null kept as null, so whatever the block says to the
        /// splice - replace, remove, leave alone - survives being carried to a worker thread.
        /// </summary>
        private static List<string> Freeze(IEnumerable<string> lines)
        {
            return lines == null ? null : lines.ToList();
        }

        private List<PluginTypeInfo> CheckedTypes()
        {
            return _lvTypes.CheckedItems.Cast<ListViewItem>().Select(i => (PluginTypeInfo)i.Tag).ToList();
        }

        private void BtnBrowse_Click(object sender, EventArgs e)
        {
            var folder = FolderPicker.Pick(this, "Select the folder containing your plugin source files", _txtFolder.Text);
            if (folder != null)
            {
                _txtFolder.Text = folder;
            }
        }

        /// <summary>
        /// Shows what the checked classes would be given, in the mode that is selected. Run
        /// whenever either of those changes, so the pane is the answer rather than a request.
        /// </summary>
        private void RenderPreview()
        {
            _previewBlocks.Clear();
            _previewMarked = Guid.Empty;

            var types = CheckedTypes();
            if (types.Count == 0)
            {
                CsSyntaxHighlighter.Plain(_txtPreview, "Tick the classes on the left to see what they would be given.");
                return;
            }

            var names = _assemblies.ToDictionary(a => a.Id, a => a.Name);
            var assembly = Guid.Empty;

            var sb = new StringBuilder();
            foreach (var type in types)
            {
                // With a class per assembly the type names alone read as one long list of
                // strangers, so each assembly announces itself once.
                if (type.AssemblyId != assembly)
                {
                    assembly = type.AssemblyId;
                    string name;
                    sb.AppendLine("// ===== " + (names.TryGetValue(assembly, out name) ? name : "Unknown assembly"));
                }

                var start = sb.Length;
                sb.AppendLine("// " + type.TypeName);

                // One class that cannot be composed is said in its own place in the list,
                // rather than emptying the pane of the dozens either side of it that can.
                IEnumerable<string> block;
                try
                {
                    // The mode that is off answers with an empty list rather than null, so the
                    // pick is by mode, not by which one answered.
                    block = _rbComment.Checked ? Remarks(type) : Attributes(type);
                }
                catch (Exception ex)
                {
                    block = new[] { "// (nothing could be composed for this class: " + ex.Message + ")" };
                }

                foreach (var line in block)
                {
                    sb.AppendLine(line);
                }

                sb.Append("public partial class " + type.ClassName);
                _previewBlocks[type.Id] = new KeyValuePair<int, int>(start, sb.Length - start);
                sb.AppendLine();
                sb.AppendLine();
            }

            // The RichTextBox keeps a bare \n for every \r\n it is given, so the offsets
            // counted above are turned into its own before they are used.
            var text = sb.ToString();
            foreach (var id in _previewBlocks.Keys.ToList())
            {
                var block = _previewBlocks[id];
                var from = BoxOffset(text, block.Key);
                _previewBlocks[id] = new KeyValuePair<int, int>(from, BoxOffset(text, block.Key + block.Value) - from);
            }

            CsSyntaxHighlighter.Apply(_txtPreview, text);

            var selected = _lvTypes.SelectedItems.Count > 0 ? _lvTypes.SelectedItems[0].Tag as PluginTypeInfo : null;
            if (selected != null)
            {
                MarkInPreview(selected.Id);
            }
        }

        private static int BoxOffset(string text, int index)
        {
            var returns = 0;
            for (var i = 0; i < index; i++)
            {
                if (text[i] == '\r') returns++;
            }

            return index - returns;
        }

        /// <summary>
        /// Brings a class's block to the top of the preview and tints it, so the row picked in
        /// either list is found in the preview without reading down it. A class that is not
        /// ticked is not in the preview, and leaves it where it is.
        /// </summary>
        private void MarkInPreview(Guid id)
        {
            KeyValuePair<int, int> block;
            if (_previewMarked != Guid.Empty && _previewBlocks.TryGetValue(_previewMarked, out block))
            {
                CsSyntaxHighlighter.Tint(_txtPreview, block.Key, block.Value, _txtPreview.BackColor);
            }

            _previewMarked = Guid.Empty;
            if (!_previewBlocks.TryGetValue(id, out block))
            {
                return;
            }

            CsSyntaxHighlighter.Tint(_txtPreview, block.Key, block.Value, PreviewMarkColor);
            CsSyntaxHighlighter.ScrollToTop(_txtPreview, block.Key);
            _previewMarked = id;
        }

        private const string GlyphFound = "✓";      // ✓
        private const string GlyphStale = "✎";      // ✎
        private const string GlyphMissing = "✗";    // ✗
        private const string GlyphAmbiguous = "⚠";  // ⚠

        /// <summary>What one look at the source folder found: whether it is there, and what is in it.</summary>
        private class FolderLook
        {
            public string Folder;
            public bool There;

            /// <summary>Null when the folder is not there, or when there is nothing yet to match against.</summary>
            public FolderScan Scan;
        }

        /// <summary>
        /// Holds the folder against the loaded registrations, off the UI thread: the read is
        /// however big somebody's src tree is. Anything that changes either side calls this;
        /// a result that arrives after the next scan started is dropped.
        ///
        /// Whether the folder is even there is asked here too, and for the same reason. A source
        /// folder is as likely as not to be somewhere else - a UNC share, a mapped drive, a sync
        /// client that has stopped syncing - and against one of those <c>Directory.Exists</c>
        /// blocks until the network gives up, which is seconds. It used to be asked straight from
        /// <see cref="UpdateButtonState"/>, which runs on every keystroke in the folder box, so
        /// typing the path to a share that was down froze the window once per character.
        /// </summary>
        private void StartScan()
        {
            var generation = ++_scanGeneration;
            var folder = _txtFolder.Text.Trim();

            if (folder.Length == 0)
            {
                _folderProbed = null;
                _folderThere = false;
                _scan = null;
                RenderScan();
                return;
            }

            // Every class fetched, ticked or surveyed, not just what is listed: the assembly rows
            // nobody ticked have Source numbers too. A class's verdict depends on its own name and
            // namespace alone, so matching more of them changes no listed class's verdict; the
            // class list, the ledger and the scan line still count only what is listed.
            var fetched = _typesByAssembly.Values.SelectMany(t => t).ToList();

            // "Not registered" is judged against everything fetched, not just what is ticked,
            // so unticking an assembly does not turn its classes into findings.
            var registeredNames = new HashSet<string>(fetched.Select(t => t.ClassName));

            // Snapshotted for the same reason: the worker must not read a set the UI thread owns.
            var stepless = new HashSet<string>(_steplessClassNames, StringComparer.Ordinal);

            // Marks left over from another folder are not stale, they are about somewhere
            // else, so they go before the new answer arrives rather than after. A rescan of
            // the same folder keeps its marks up, because they are still very nearly true
            // and blanking the column on the way back from a write reads as a fault.
            if (_scan != null && !string.Equals(_scan.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                _scan = null;
                RenderScan();
            }

            var match = _typesByAssembly.Count > 0;
            _lblScanStatus.Text = string.Equals(_folderProbed, folder, StringComparison.OrdinalIgnoreCase)
                ? "Scanning..."
                : "Looking for that folder...";

            Task.Run(() =>
            {
                // Directory.Exists answers false rather than throwing, whatever went wrong, which
                // is the answer to give here: to somebody choosing a folder, one that cannot be
                // reached and one that is not there are the same folder.
                var look = new FolderLook { Folder = folder, There = Directory.Exists(folder) };
                if (look.There && match)
                {
                    look.Scan = SourceScanner.Scan(folder, fetched, registeredNames, stepless);
                }

                return look;
            }).ContinueWith(t =>
            {
                if (IsDisposed || !IsHandleCreated)
                {
                    return;
                }

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (generation != _scanGeneration || IsDisposed)
                        {
                            return;
                        }

                        // The only thing above that can throw is the scan, and the scan only runs
                        // once the folder has answered - so a fault is a folder that is there and
                        // could not be read, and the probe still stands.
                        _folderProbed = folder;
                        _folderThere = t.IsFaulted || t.Result.There;
                        _scan = t.IsFaulted ? null : t.Result.Scan;

                        ReadModeFromFiles();
                        RenderScan();
                        if (t.IsFaulted)
                        {
                            _lblScanStatus.Text = "Scan failed: " + t.Exception.GetBaseException().Message;
                        }
                    }));
                }
                catch (InvalidOperationException)
                {
                    // The handle went away between the check and the call: nobody to tell.
                }
            });
        }

        /// <summary>
        /// The first scan of a folder that finds this tool's output in it sets the mode to
        /// what most of its classes carry, so the tool opens on the mode the code is in rather
        /// than one press from turning every file over. The remembered mode stands when the
        /// files carry nothing or are evenly split. Only the classes on the list count, which
        /// are the ones a Write would touch.
        /// </summary>
        private void ReadModeFromFiles()
        {
            var scan = _scan;
            if (scan == null || string.Equals(_modeReadFrom, scan.Folder, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _modeNote = null;
            int attributes = 0, comments = 0;
            foreach (ListViewItem item in _lvTypes.Items)
            {
                var type = (PluginTypeInfo)item.Tag;
                ClassMatch match;
                if (!scan.Matches.TryGetValue(type.Id, out match) || match.Kind != MatchKind.Found)
                {
                    continue;
                }

                switch (CodeFileWriter.Carried(match.Code, type.ClassName))
                {
                    case CodeFileWriter.CarriedOutput.Attributes: attributes++; break;
                    case CodeFileWriter.CarriedOutput.Comment: comments++; break;
                }
            }

            if (attributes == 0 && comments == 0)
            {
                // Nothing to go by yet - a new project, or the assemblies that have output are
                // still loading. The next scan asks again.
                return;
            }

            _modeReadFrom = scan.Folder;
            if (attributes == comments)
            {
                return;
            }

            var comment = comments > attributes;
            if (comment == _rbComment.Checked)
            {
                return;
            }

            _restoringMode = true;
            try
            {
                _rbComment.Checked = comment;
                _rbAttributes.Checked = !comment;
            }
            finally
            {
                _restoringMode = false;
            }

            _modeNote = comment
                ? "mode set from the files: summary comment"
                : "mode set from the files: Xrm Tools attributes";

            // The handler was held off, so what follows from the mode - the preview and the
            // definitions button - is asked for here. The marks are drawn by the caller.
            UpdateButtonState();
        }

        /// <summary>
        /// Draws the one scan everywhere it shows: glyphs on the class rows, roll-ups on the
        /// assembly rows, the ledger in the middle column, and the two status lines. Also run
        /// without a new scan when the mode switches, because staleness is a question about
        /// the output that is selected.
        /// </summary>
        private void RenderScan()
        {
            var scan = _scan;

            // Worked out for every class the scan matched, listed or not, so an assembly nobody
            // ticked can say how many of its files are stale. Once per render, and read from here
            // by every pane that describes a class.
            _staleTypes.Clear();
            _writeStates.Clear();
            if (scan != null)
            {
                foreach (var type in _typesByAssembly.Values.SelectMany(t => t))
                {
                    ClassMatch found;
                    if (!scan.Matches.TryGetValue(type.Id, out found) || found.Kind != MatchKind.Found)
                    {
                        continue;
                    }

                    var state = StateOf(type, found.Code);
                    _writeStates[type.Id] = state;
                    if (state == CodeFileWriter.WriteState.Stale || state == CodeFileWriter.WriteState.OtherMode)
                    {
                        _staleTypes.Add(type.Id);
                    }
                }
            }

            _lvTypes.BeginUpdate();
            foreach (ListViewItem item in _lvTypes.Items)
            {
                var type = (PluginTypeInfo)item.Tag;
                ClassMatch match;
                string glyph = string.Empty, words = string.Empty, detail = null, file = null;
                var color = SystemColors.GrayText;
                bool stale;

                if (scan != null && scan.Matches.TryGetValue(type.Id, out match))
                {
                    Describe(type, match, out glyph, out words, out detail, out file, out color, out stale);
                }

                var cell = item.SubItems[2];
                cell.Text = glyph.Length == 0 ? string.Empty : glyph + " " + words;
                cell.ForeColor = color;
                cell.Tag = detail;
                item.ToolTipText = (file == null ? type.TypeName : type.TypeName + "\r\n" + file)
                    + (_newTypes.Contains(type.Id) ? "\r\n" + NewNote : string.Empty)
                    + ProfiledNote(type.Steps.Where(s => s.IsProfiled).ToList());
            }

            _lvTypes.EndUpdate();

            AnnotateAssemblies();
            RenderSourceList();

            var ambiguities = scan == null
                ? 0
                : _lvTypes.Items.Cast<ListViewItem>()
                    .Select(i => (PluginTypeInfo)i.Tag)
                    .Count(t => scan.Matches.ContainsKey(t.Id) && scan.Matches[t.Id].Kind == MatchKind.Ambiguous);
            _chkWriteAmbiguous.Visible = ambiguities > 0;

            _lblScanStatus.Text = ScanSummary() + (_modeNote == null ? string.Empty : " · " + _modeNote);
            UpdateButtonState();
        }

        /// <summary>One class's verdict, in every voice that reports it.</summary>
        private void Describe(PluginTypeInfo type, ClassMatch match, out string glyph, out string words,
            out string detail, out string file, out Color color, out bool stale)
        {
            stale = false;
            file = null;
            switch (match.Kind)
            {
                case MatchKind.NotFound:
                    glyph = GlyphMissing;
                    words = "no file";
                    detail = "No .cs file under the source folder declares this class.";
                    color = GlyphRed;
                    return;

                case MatchKind.Ambiguous:
                    glyph = GlyphAmbiguous;
                    words = match.Candidates.Count + " files";
                    detail = match.Candidates.Count + " files declare this class:\r\n"
                             + string.Join("\r\n", match.Candidates.Select(f => "  " + Relative(_scan.Folder, f)));
                    color = GlyphAmber;
                    return;

                default:
                    CodeFileWriter.WriteState state;
                    if (!_writeStates.TryGetValue(type.Id, out state))
                    {
                        state = StateOf(type, match.Code);
                    }

                    file = Relative(_scan.Folder, match.File);
                    stale = state == CodeFileWriter.WriteState.Stale || state == CodeFileWriter.WriteState.OtherMode;
                    if (state == CodeFileWriter.WriteState.OtherMode)
                    {
                        glyph = GlyphStale;
                        words = _rbAttributes.Checked ? "has comment" : "has attributes";
                        detail = _rbAttributes.Checked
                            ? "Write will replace Summary Comment with Xrm Tools attributes."
                            : "Write will replace Xrm Tools attributes with Summary Comment.";
                        color = GlyphAmber;
                    }
                    else if (stale)
                    {
                        glyph = GlyphStale;
                        words = "stale";
                        detail = "Has this tool's output, but it no longer matches the registration.";
                        color = GlyphAmber;
                    }
                    else
                    {
                        glyph = GlyphFound;
                        words = state == CodeFileWriter.WriteState.Current ? "current" : "found";
                        detail = state == CodeFileWriter.WriteState.Current
                            ? "Already says exactly what the registration says."
                            : "Nothing written yet.";
                        color = GlyphGreen;
                    }

                    return;
            }
        }

        /// <summary>
        /// The per-assembly roll-up: how many of its classes have a file, and the worst thing
        /// the scan found among them, so a bad assembly reads before its group is opened.
        /// </summary>
        private void AnnotateAssemblies()
        {
            var scan = _scan;
            foreach (ListViewItem item in _lvAssemblies.Items)
            {
                var assembly = (AssemblyInfo)item.Tag;
                var cell = item.SubItems[1];

                if (_typesInFlight.Contains(assembly.Id) || _surveyInFlight.Contains(assembly.Id))
                {
                    cell.Text = "…";
                    cell.ForeColor = SystemColors.GrayText;
                    cell.Tag = "Reading its registered classes.";
                    continue;
                }

                string failure;
                if (_surveyFailed.TryGetValue(assembly.Id, out failure))
                {
                    cell.Text = "?";
                    cell.ForeColor = SystemColors.GrayText;
                    cell.Tag = "Could not read its classes: " + failure.TrimEnd('.') + ". "
                               + (_checkedAssemblies.Contains(assembly.Id) ? "Untick and tick it again to try again." : "Tick it to try again.");
                    continue;
                }

                List<PluginTypeInfo> types;
                if (!_typesByAssembly.TryGetValue(assembly.Id, out types))
                {
                    cell.Text = string.Empty;
                    cell.Tag = _calledOff.Contains(assembly.Id)
                        ? "Not read: the fetch was cancelled. Untick and tick it again to ask once more."
                        : Service == null || !_loaded ? "Tick it to read what is registered in it."
                        : "Not read yet. Tick it to read it now.";
                    continue;
                }

                // Asked before the folder is. Having no step to document is a fact about the
                // registration rather than about the folder, and holding it back until a folder is
                // chosen leaves the row blank beside a class list the assembly is missing from,
                // with nothing anywhere saying why.
                if (types.Count == 0)
                {
                    cell.Text = "—";
                    cell.ForeColor = SystemColors.GrayText;
                    cell.Tag = "Registered, but no step is registered against any class in it.";
                    continue;
                }

                if (scan == null)
                {
                    cell.Text = string.Empty;
                    cell.Tag = types.Count + " classes. Choose the source folder to match them against.";
                    continue;
                }

                int found = 0, missing = 0, ambiguous = 0, stale = 0;
                foreach (var type in types)
                {
                    ClassMatch match;
                    if (!scan.Matches.TryGetValue(type.Id, out match))
                    {
                        continue;
                    }

                    if (match.Kind == MatchKind.Found)
                    {
                        found++;
                        if (_staleTypes.Contains(type.Id)) stale++;
                    }
                    else if (match.Kind == MatchKind.Ambiguous) ambiguous++;
                    else missing++;
                }

                // The worst of it in words rather than as a mark. A glyph says how bad without
                // saying which, and "no file" and "declared in two files" are two different
                // afternoons - one is a folder pointed somewhere else, the other is a decision
                // only the reader can make. Said here rather than found by opening the group.
                // The words are the class list's own, so the two panes never disagree.
                var worst = missing > 0 ? missing + " not found"
                    : ambiguous > 0 ? ambiguous + " ambiguous"
                    : stale > 0 ? stale + " stale"
                    : string.Empty;

                cell.Text = found + "/" + types.Count + (worst.Length == 0 ? string.Empty : " · " + worst);
                cell.ForeColor = missing > 0 ? GlyphRed : ambiguous > 0 || stale > 0 ? GlyphAmber : GlyphGreen;

                // The cell has room for the worst one only; the rest are here.
                var trouble = new List<string>();
                if (missing > 0) trouble.Add(missing + " with no file");
                if (ambiguous > 0) trouble.Add(ambiguous + " declared in more than one file");
                if (stale > 0) trouble.Add(stale + " written before and now out of date");
                cell.Tag = found + " of " + types.Count + " classes matched to a file"
                           + (trouble.Count == 0 ? "." : " · " + string.Join(" · ", trouble));
            }

            RequestFit();
        }

        /// <summary>
        /// The tip on an assembly's name: the name itself only when the cell cuts it short, then
        /// what the row has no column for - its key, whether it came in a managed solution, and
        /// the isolation that used to be a column until it read "Sandbox" all the way down -
        /// then anything worth knowing about it. Asked when it shows, so it is never stale.
        /// </summary>
        private Func<bool, string> AssemblyTip(AssemblyInfo assembly)
        {
            return cutShort =>
            {
                var lines = new List<string>();
                if (cutShort)
                {
                    lines.Add("assembly: " + assembly.Name);
                }

                lines.Add("public key token: " + (string.IsNullOrEmpty(assembly.PublicKeyToken) ? "none" : assembly.PublicKeyToken));
                lines.Add("solution: " + (assembly.IsManaged ? "managed" : "unmanaged"));
                lines.Add("isolation: " + (assembly.IsolationMode == 2 ? "sandbox" : "none, full trust"));
                // Every row on screen has been read, ticked or not, so a class added to one nobody
                // ticked is news too - said here, since its row is in no list. Not for an assembly
                // that is new itself, every class of which is.
                List<PluginTypeInfo> types;
                var freshClasses = !_newAssemblies.Contains(assembly.Id) && _typesByAssembly.TryGetValue(assembly.Id, out types)
                    ? types.Count(t => _newTypes.Contains(t.Id))
                    : 0;
                var notes = (_newAssemblies.Contains(assembly.Id) ? "\r\n" + NewNote : string.Empty)
                            + (freshClasses == 0 ? string.Empty : "\r\n" + Counted(freshClasses, "class", "classes") + " new since last time.")
                            + ProfiledNote(ProfiledSteps(assembly));
                return string.Join("\r\n", lines) + (notes.Length == 0 ? string.Empty : "\r\n" + notes);
            };
        }

        /// <summary>
        /// The middle column's ledger: every verdict as a row, in the class list's order, with
        /// the folder's own surprises - plugin classes nothing registers - at the bottom.
        /// </summary>
        private void RenderSourceList()
        {
            var scan = _scan;

            _lvSource.BeginUpdate();
            _lvSource.Items.Clear();
            _lvSource.Groups.Clear();

            if (scan != null)
            {
                var listed = _lvTypes.Items.Cast<ListViewItem>().Select(i => (PluginTypeInfo)i.Tag).ToList();
                var verdicts = listed
                    .Where(t => scan.Matches.ContainsKey(t.Id))
                    .Select(t => new { Type = t, Match = scan.Matches[t.Id] })
                    .ToList();

                // Stale is a state of a matched file rather than a fourth kind of match, and it
                // is the only one the reader can act on with one press: these are exactly the
                // files Write is about to change. Inside "Matched" it was a word on a row, which
                // is no way to answer "what have I got to rewrite".
                var matched = verdicts.Where(v => v.Match.Kind == MatchKind.Found).ToList();
                var stale = matched.Where(v => _staleTypes.Contains(v.Type.Id)).ToList();
                var current = matched.Where(v => !_staleTypes.Contains(v.Type.Id)).ToList();
                var missing = verdicts.Where(v => v.Match.Kind == MatchKind.NotFound).ToList();
                var ambiguous = verdicts.Where(v => v.Match.Kind == MatchKind.Ambiguous).ToList();

                // "Nothing registers this class" is a claim about every registration there is, and
                // while one is still on the wire there is no answer to give. It is a stated
                // finding rather than a blank cell, and would name half the folder for as long as
                // somebody was waiting - then take it all back.
                //
                // An empty group draws nothing at all, so the heading below is never the thing
                // that says why; the scan's status line is, and says "still loading" for exactly
                // as long as the rows are held back.
                var waiting = SurveyPending;

                var groupMatched = new ListViewGroup("Matched (" + current.Count + ")");
                var groupStale = new ListViewGroup("Stale (" + stale.Count + ")");
                var groupMissing = new ListViewGroup("Not found (" + missing.Count + ")");
                var groupAmbiguous = new ListViewGroup("Ambiguous (" + ambiguous.Count + ")");
                // Split rather than counted together: one is a class nobody registered, the other
                // is registered and one step short of anything to document. Reading the second as
                // the first sends somebody off to register what is already registered.
                var unregistered = scan.Unregistered.Where(u => !u.Stepless).ToList();
                var stepless = scan.Unregistered.Where(u => u.Stepless).ToList();

                var groupStepless = new ListViewGroup(waiting
                    ? "Registered, no steps (still loading)"
                    : "Registered, no steps (" + stepless.Count + ")");
                var groupUnregistered = new ListViewGroup(waiting
                    ? "In folder, not registered (still loading)"
                    : "In folder, not registered (" + unregistered.Count + ")");
                _lvSource.Groups.AddRange(new[]
                {
                    groupMatched, groupStale, groupMissing, groupAmbiguous, groupStepless, groupUnregistered
                });

                foreach (var v in matched)
                {
                    string glyph, words, detail, file;
                    Color color;
                    bool isStale;
                    Describe(v.Type, v.Match, out glyph, out words, out detail, out file, out color, out isStale);

                    var item = new ListViewItem(Relative(scan.Folder, v.Match.File),
                        isStale ? groupStale : groupMatched)
                    {
                        Tag = v.Type.Id,
                        UseItemStyleForSubItems = false
                    };
                    item.SubItems[0].Tag = FileTip(v.Type, item.Text, detail);
                    var state = item.SubItems.Add(words);
                    state.ForeColor = color;
                    state.Tag = detail;
                    _lvSource.Items.Add(item);
                }

                foreach (var v in missing)
                {
                    var item = new ListViewItem(v.Type.ClassName, groupMissing)
                    {
                        Tag = v.Type.Id,
                        ForeColor = GlyphRed,
                        UseItemStyleForSubItems = false
                    };
                    var state = item.SubItems.Add("no file");
                    state.ForeColor = GlyphRed;
                    state.Tag = "No .cs file under the source folder declares this class.";
                    item.SubItems[0].Tag = FileTip(v.Type, null, (string)state.Tag);
                    _lvSource.Items.Add(item);
                }

                foreach (var v in ambiguous)
                {
                    var item = new ListViewItem(v.Type.ClassName, groupAmbiguous)
                    {
                        Tag = v.Type.Id,
                        ForeColor = GlyphAmber,
                        UseItemStyleForSubItems = false
                    };
                    var sentence = v.Match.Candidates.Count + " files declare this class. Write leaves it alone "
                                   + "unless told to write to both.";
                    item.SubItems[0].Tag = FileTip(v.Type, null, sentence);
                    var state = item.SubItems.Add(v.Match.Candidates.Count + " files");
                    state.ForeColor = GlyphAmber;
                    state.Tag = sentence;
                    _lvSource.Items.Add(item);

                    foreach (var candidate in v.Match.Candidates)
                    {
                        var row = new ListViewItem("    " + Relative(scan.Folder, candidate), groupAmbiguous)
                        {
                            Tag = v.Type.Id,
                            ForeColor = SystemColors.GrayText,
                            UseItemStyleForSubItems = false
                        };
                        row.SubItems[0].Tag = FileTip(v.Type, row.Text.Trim(), null);
                        row.SubItems.Add(string.Empty);
                        _lvSource.Items.Add(row);
                    }
                }

                foreach (var local in waiting ? Enumerable.Empty<LocalClass>() : scan.Unregistered)
                {
                    var item = new ListViewItem(Relative(scan.Folder, local.File),
                        local.Stepless ? groupStepless : groupUnregistered)
                    {
                        ForeColor = SystemColors.GrayText,
                        UseItemStyleForSubItems = false
                    };
                    var state = item.SubItems.Add(local.ClassName);
                    state.ForeColor = SystemColors.GrayText;
                    state.Tag = local.Stepless
                        ? "Registered as a plugin type, with no step registered against it. "
                          + "There is nothing to document until there is a step."
                        : "Implements IPlugin, directly or through a base, but no assembly on the list "
                          + "registers it. An assembly the switches or the filter hide is not read.";
                    item.SubItems[0].Tag = FileTip(null, local.ClassName, item.Text, (string)state.Tag);
                    _lvSource.Items.Add(item);
                }
            }

            _lvSource.EndUpdate();
            RequestFit();
        }

        /// <summary>
        /// The tip on a file row in the middle column: which assembly and class it belongs to, the
        /// path only when the cell cuts it short, then what a Write would do with it.
        /// </summary>
        private Func<bool, string> FileTip(PluginTypeInfo type, string path, string state)
        {
            var assembly = _assemblies.FirstOrDefault(a => a.Id == type.AssemblyId);
            return FileTip(assembly == null ? null : assembly.Name, type.TypeName, path, state);
        }

        private static Func<bool, string> FileTip(string assembly, string className, string path, string state)
        {
            return cutShort =>
            {
                var lines = new List<string>();
                if (!string.IsNullOrEmpty(assembly))
                {
                    lines.Add("assembly: " + assembly);
                }

                lines.Add("class name: " + className);
                if (cutShort && !string.IsNullOrEmpty(path))
                {
                    lines.Add("path: " + path);
                }

                var head = string.Join("\r\n", lines);
                return string.IsNullOrEmpty(state) ? head : head + "\r\n\r\n" + state;
            };
        }

        /// <summary>The middle column's status line, or the reason there is nothing to say.</summary>
        private string ScanSummary()
        {
            var scan = _scan;
            if (scan == null)
            {
                var folder = _txtFolder.Text.Trim();
                var probed = string.Equals(_folderProbed, folder, StringComparison.OrdinalIgnoreCase);
                return folder.Length == 0 ? "Choose the folder your plugin source is in." :
                    !probed ? "Looking for that folder..." :
                    !_folderThere ? "No folder at that path." :
                    _typesByAssembly.Count == 0 ? "Load the assemblies to match against." :
                    string.Empty;
            }

            int matched = 0, stale = 0, missing = 0, ambiguous = 0;
            foreach (ListViewItem item in _lvTypes.Items)
            {
                var type = (PluginTypeInfo)item.Tag;
                ClassMatch match;
                if (!scan.Matches.TryGetValue(type.Id, out match))
                {
                    continue;
                }

                switch (match.Kind)
                {
                    case MatchKind.Found:
                        matched++;
                        if (_staleTypes.Contains(type.Id))
                        {
                            stale++;
                        }

                        break;
                    case MatchKind.NotFound:
                        missing++;
                        break;
                    default:
                        ambiguous++;
                        break;
                }
            }

            var parts = new List<string> { matched + " matched" + (stale > 0 ? " (" + stale + " stale)" : string.Empty) };
            if (missing > 0) parts.Add(missing + " not found");
            if (ambiguous > 0) parts.Add(ambiguous + " ambiguous");
            // Counted against every registration there is, so not counted at all until there is.
            if (SurveyPending)
            {
                parts.Add("still loading");
            }
            else
            {
                // Counted apart for the reason they are listed apart: a registered class is not an
                // unregistered one, whatever else it is missing.
                var stepless = scan.Unregistered.Count(u => u.Stepless);
                var unregistered = scan.Unregistered.Count - stepless;
                if (unregistered > 0) parts.Add(unregistered + " unregistered");
                if (stepless > 0) parts.Add(stepless + " with no steps");
            }
            return string.Join(" · ", parts);
        }

        /// <summary>
        /// What Write would do right now, for the hint line: the button answers with a number
        /// rather than a click finding out.
        /// </summary>
        private string WritePlan()
        {
            var scan = _scan;
            if (scan == null)
            {
                return string.Empty;
            }

            int writable = 0, missing = 0, ambiguous = 0;
            foreach (ListViewItem item in _lvTypes.CheckedItems)
            {
                var type = (PluginTypeInfo)item.Tag;
                ClassMatch match;
                if (!scan.Matches.TryGetValue(type.Id, out match))
                {
                    continue;
                }

                if (match.Kind == MatchKind.Found) writable++;
                else if (match.Kind == MatchKind.NotFound) missing++;
                else ambiguous++;
            }

            var writeAmbiguous = _chkWriteAmbiguous.Visible && _chkWriteAmbiguous.Checked;
            var total = writable + (writeAmbiguous ? ambiguous : 0);
            var skipped = missing + (writeAmbiguous ? 0 : ambiguous);
            if (total == 0 && skipped == 0)
            {
                return string.Empty;
            }

            var text = "Will write " + total + (total == 1 ? " class" : " classes");
            if (skipped > 0)
            {
                var reasons = new List<string>();
                if (missing > 0) reasons.Add(missing + " no file");
                if (!writeAmbiguous && ambiguous > 0) reasons.Add(ambiguous + " ambiguous");
                text += " · " + skipped + " skipped (" + string.Join(", ", reasons) + ")";
            }

            return text;
        }

        private void LvTypes_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
        {
            if (!e.IsSelected || _syncingSelection)
            {
                return;
            }

            var type = e.Item.Tag as PluginTypeInfo;
            if (type != null)
            {
                Acknowledge(type.Id, _readTypes);
                EchoSelection(_lvSource, item => item.Tag is Guid && (Guid)item.Tag == type.Id);
                EchoSelection(_lvAssemblies, item => ((AssemblyInfo)item.Tag).Id == type.AssemblyId);
                MarkInPreview(type.Id);
            }
        }

        private void LvSource_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
        {
            if (!e.IsSelected || _syncingSelection || !(e.Item.Tag is Guid))
            {
                return;
            }

            var id = (Guid)e.Item.Tag;
            EchoSelection(_lvTypes, item => ((PluginTypeInfo)item.Tag).Id == id);
            var type = _lvTypes.Items.Cast<ListViewItem>().Select(i => (PluginTypeInfo)i.Tag).FirstOrDefault(t => t.Id == id);
            if (type != null)
            {
                EchoSelection(_lvAssemblies, item => ((AssemblyInfo)item.Tag).Id == type.AssemblyId);
            }

            MarkInPreview(id);
        }

        /// <summary>
        /// The other lists follow along, so a red row, the class it is about and the assembly
        /// that class came from are never found by reading lists against each other.
        /// </summary>
        private void EchoSelection(ListView list, Func<ListViewItem, bool> matches)
        {
            _syncingSelection = true;
            try
            {
                list.SelectedItems.Clear();
                foreach (ListViewItem item in list.Items)
                {
                    if (matches(item))
                    {
                        item.Selected = true;
                        item.EnsureVisible();
                        break;
                    }
                }
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private static string Relative(string folder, string path)
        {
            return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                ? path.Substring(folder.Length).TrimStart('\\', '/')
                : path;
        }

        private void BtnWrite_Click(object sender, EventArgs e)
        {
            var folder = _txtFolder.Text.Trim();
            var types = CheckedTypes();
            var writeAmbiguous = _chkWriteAmbiguous.Visible && _chkWriteAmbiguous.Checked;

            // Both emitters are asked on this thread and the answers frozen, because they
            // read the mode radios and the experimental options: the work below runs on a
            // worker, where touching a control is not allowed.
            //
            // A class whose output cannot be composed is carried over as the failure it is
            // and thrown where the writer catches it, so it lands in the report's Failed
            // section by name, beside the files that could not be written, rather than
            // taking the batch and the tab with it.
            var output = new Dictionary<Guid, ClassOutput>();
            var unemitted = new Dictionary<Guid, string>();
            foreach (var type in types)
            {
                try
                {
                    output[type.Id] = new ClassOutput
                    {
                        Remarks = Freeze(Remarks(type)),
                        Attributes = Freeze(Attributes(type))
                    };
                }
                catch (Exception ex)
                {
                    unemitted[type.Id] = ex.Message;
                }
            }

            Func<PluginTypeInfo, ClassOutput> compose = t =>
            {
                string failure;
                if (unemitted.TryGetValue(t.Id, out failure))
                {
                    throw new InvalidOperationException("nothing could be composed for this class: " + failure);
                }

                return output[t.Id];
            };

            // Held down for the duration, because the button is otherwise live throughout its own
            // write, and two writers over the same files at once is not something to offer.
            Busy("Writing " + types.Count + (types.Count == 1 ? " class..." : " classes..."));

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Writing " + types.Count + (types.Count == 1 ? " class..." : " classes..."),
                // Said per class rather than once, because on a disk an antivirus is reading
                // behind the tool a hundred classes take long enough to look like a hang.
                Work = (worker, args) => args.Result = SourceWriter.Write(
                    folder, types, writeAmbiguous, compose,
                    (done, total, name) => worker.ReportProgress(
                        total == 0 ? 0 : done * 100 / total,
                        name == null
                            ? "Reading the folder..."
                            : "Writing " + (done + 1) + " of " + total + "..." + Environment.NewLine + name)),
                ProgressChanged = step =>
                {
                    if (!IsDisposed)
                    {
                        SetWorkingMessage((string)step.UserState, 340, 150);
                    }
                },
                PostWorkCallBack = args =>
                {
                    if (IsDisposed)
                    {
                        return;
                    }

                    Idle();

                    if (args.Error != null)
                    {
                        // Whatever the folder was when the marks were drawn, it is in doubt now:
                        // the usual reason a write throws outright rather than reporting per
                        // class is that the folder itself has gone or turned into something else.
                        StartScan();
                        MessageBox.Show(args.Error.Message, "Write failed",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    var report = (WriteReport)args.Result;

                    // A tally of what happened to which file, not source, so it is left uncoloured.
                    _previewBlocks.Clear();
                    _previewMarked = Guid.Empty;
                    CsSyntaxHighlighter.Plain(_txtPreview, report.Format());

                    // What was stale is now current, and the marks should say so without being
                    // asked. Started before the report is read rather than after, so the folder is
                    // being reread while somebody is looking at the dialog.
                    StartScan();

                    MessageBox.Show(
                        report.Written.Count + " file(s) updated, " + report.Unchanged.Count
                        + " unchanged, " + report.Skipped + " skipped.",
                        "Write complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            });
        }

        /// <summary>
        /// The one write that was still on the UI thread. Both halves of it - asking whether the
        /// file is there and putting it there - are questions for whatever the source folder
        /// lives on, and that is as likely to be a share as a disk. Two steps rather than one
        /// because the prompt in the middle can only be asked here.
        /// </summary>
        private void BtnCreateDefinitions_Click(object sender, EventArgs e)
        {
            var target = Path.Combine(_txtFolder.Text.Trim(), AttributeDefinitions.FileName);

            Busy("Looking for " + AttributeDefinitions.FileName + "...");
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Looking for " + AttributeDefinitions.FileName + "...",
                Work = (worker, args) => args.Result = AttributeDefinitions.StateOf(target),
                PostWorkCallBack = args =>
                {
                    if (IsDisposed)
                    {
                        return;
                    }

                    Idle();

                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error);
                        return;
                    }

                    var state = (AttributeDefinitions.FileState)args.Result;

                    // Already right: nothing to ask and nothing to write, so the file keeps its
                    // date and git sees no change.
                    if (state == AttributeDefinitions.FileState.Current)
                    {
                        _previewBlocks.Clear();
                        _previewMarked = Guid.Empty;
                        CsSyntaxHighlighter.Apply(_txtPreview, AttributeDefinitions.Source);
                        MessageBox.Show(
                            target + Environment.NewLine + Environment.NewLine
                            + "is already up to date. Nothing was written.",
                            "Attribute definitions up to date", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    if (state == AttributeDefinitions.FileState.Different)
                    {
                        var overwrite = MessageBox.Show(
                            "Modified version of " + AttributeDefinitions.FileName + " already exists in that folder."
                            + Environment.NewLine + "Overwrite it?",
                            "File exists", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                        if (overwrite != DialogResult.Yes)
                        {
                            return;
                        }
                    }

                    WriteDefinitions(target);
                }
            });
        }

        private void WriteDefinitions(string target)
        {
            Busy("Writing " + AttributeDefinitions.FileName + "...");
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Writing " + AttributeDefinitions.FileName + "...",
                Work = (worker, args) =>
                    File.WriteAllText(target, AttributeDefinitions.Source, new UTF8Encoding(true)),
                PostWorkCallBack = args =>
                {
                    if (IsDisposed)
                    {
                        return;
                    }

                    Idle();

                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error);
                        return;
                    }

                    _previewBlocks.Clear();
                    _previewMarked = Guid.Empty;
                    CsSyntaxHighlighter.Apply(_txtPreview, AttributeDefinitions.Source);
                    MessageBox.Show(
                        "Wrote " + target + Environment.NewLine + Environment.NewLine
                        + "Do not also reference the XrmTools.Meta.Attributes NuGet package in this project. "
                        + "It generates the same types and you will get duplicate type errors."
                        + Environment.NewLine + Environment.NewLine
                        + "These attributes are Xrm Tools' own, and Xrm Tools reads them back to deploy and "
                        + "register the assembly from your source. Worth a look:"
                        + Environment.NewLine + "https://github.com/rezanid/xrmtools",
                        "Attribute definitions created", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            });
        }

        /// <summary>The source folder is ours for the moment, and the hint says what for.</summary>
        private void Busy(string what)
        {
            _folderBusy = what;
            UpdateButtonState();
        }

        private void Idle()
        {
            _folderBusy = null;
            UpdateButtonState();
        }
    }
}
