using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using NAudio.Midi;
using Ephemera.NBagOfTricks;
using Ephemera.NBagOfUis;
using Ephemera.MidiLib;
using static Midifrier.MidiDataFile;



namespace Midifrier
{
    public partial class MainForm : Form
    {
        #region Types
        /// <summary>State machine state.</summary>
        public enum RunState { Stopped, Playing, Paused, Complete, Error }

        /// <summary>State machine input.</summary>
        public enum Event { Stop, Play, Rewind, Complete }
        #endregion

        #region Fields
        /// <summary>My logger.</summary>
        readonly Logger _logger = LogManager.CreateLogger("Main");

        /// <summary>Current global user settings.</summary>
        readonly UserSettings _settings;

        /// <summary>Current file.</summary>
        string _fn = "";

        /// <summary>The fast timer.</summary>
        readonly MmTimerEx _mmTimer = new();

        /// <summary>Midi events from the input file.</summary>
        MidiDataFile _mdata = new();

        /// <summary>Midi events per output.</summary>
        readonly Dictionary<MidiOutput, List<BaseEvent>> _outputEvents = [];

        /// <summary>Drums may be on unusual channel. TODO1 works?</summary>
        int _drumChannel = MidiDefs.DEFAULT_DRUM_CHANNEL;

        /// <summary>Service.</summary>
        readonly MidiManager MM;

        /// <summary>Current state.</summary>
        RunState _state = RunState.Stopped;
        #endregion

        #region Lifecycle
        /// <summary>
        /// Constructor.
        /// </summary>
        public MainForm()
        {
            // Must do this first before initializing.
            string appDir = MiscUtils.GetAppDataDir("Midifrier", "Ephemera");
            _settings = (UserSettings)UserSettings.Load(appDir, typeof(UserSettings));

            InitializeComponent();
            MM = new(Controls);

            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);

            // Init logging.
            LogManager.MinLevelFile = _settings.FileLogLevel;
            LogManager.MinLevelNotif = _settings.NotifLogLevel;
            LogManager.LogMessage += LogMessage;
            LogManager.Run(Path.Join(appDir, "log.txt"), 100000);

            // Init main form from settings
            WindowState = FormWindowState.Normal;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(_settings.FormGeometry.X, _settings.FormGeometry.Y);
            Size = new Size(_settings.FormGeometry.Width, _settings.FormGeometry.Height);

            // Other inits.
            KeyPreview = true; // for routing kbd strokes through OnKeyDown - TODO also checks listbox, they're fighting.
            SetText();

            // The text output.
            tvInfo.Font = Font;
            tvInfo.WordWrap = true;
            tvInfo.Matchers =
            [
                new("ERR", Color.Red),
                new("WRN", Color.Green),
            ];

            // Other UI configs.
            toolStrip.Renderer = new ToolStripCheckBoxRenderer() { SelectedColor = _settings.DrawColor };
            btnAutoplay.Checked = _settings.Autoplay;
            btnLoop.Checked = _settings.Loop;
            timeBar.DrawColor = _settings.DrawColor;
            //timeBar.SelectedColor
            timeBar.Snap = SnapType.Beat; //FourBar
            timeBar.GridLines = 4 * MusicTime.SubbeatsPerBar;

            // FilTree settings.
            ftree.RootDirs = _settings.RootDirs;
            var s = MidiDataFile.MIDI_FILE_TYPES + MidiDataFile.STYLE_FILE_TYPES;
            ftree.FilterExts = s.SplitByTokens("|;*");
            ftree.SplitterPosition = _settings.SplitterPosition;
            //ftree.SingleClickSelect = _settings.SingleClickSelect;
            ftree.RecentFiles = _settings.RecentFiles;
            ftree.InitTree();

            sldBPM.Resolution = _settings.TempoResolution;
            sldBPM.DrawColor = _settings.DrawColor;
            sldBPM.Maximum = 200;
            sldBPM.Minimum = 50;
            sldBPM.Resolution = 5;
            sldBPM.Value = MidiDataFile.DEFAULT_TEMPO;

            sldVolume.Maximum = 2.0;
            sldVolume.Minimum = 0.0;
            sldVolume.Resolution = 0.1;
            sldVolume.DrawColor = _settings.DrawColor;
            sldVolume.Value = _settings.Volume;

            // Init channels and selectors.
            for (int i = MidiDefs.MIN_CHANNEL; i <= MidiDefs.MAX_CHANNEL; i++)
            {
                cmbDrumChannel.Items.Add(i);
            }
            cmbDrumChannel.SelectedIndex = _drumChannel - 1;

            // Hook up some simple handlers.
            btnRewind.Click += (_, __) => UpdateState(Event.Rewind);
            btnKillMidi.Click += (_, __) => MM.KillAll();
            sldBPM.ValueChanged += (_, __) => SetTimer();
            btnAutoplay.Click += (_, __) => _settings.Autoplay = btnAutoplay.Checked;
            btnLoop.Click += (_, __) => _settings.Loop = btnLoop.Checked;
            btnPlay.Click += Play_Click;
            MenuStrip.MenuActivate += (_, __) => UpdateUi();

            // Run timer.
            SetTimer();
        }

        /// <summary>
        /// Form is legal now. Init things that want to log.
        /// </summary>
        /// <param name="e"></param>
        protected override void OnLoad(EventArgs e)
        {
//            // Set up output device.
//            if (MM.GetOutputDevice(_settings.OutputDevice) is null)
//            {
//                _logger.Error($"Invalid midi output device:{_settings.OutputDevice}");
//            }

            // Initialize tree from user settings.
            InitNavigator();

            base.OnLoad(e);
        }

        /// <summary>
        /// Clean up on shutdown. Dispose() will get the rest.
        /// </summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            LogManager.Stop();
            UpdateState(Event.Stop);
            SaveSettings();

            base.OnFormClosing(e);
        }

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            // Stop and destroy mmtimer.
            Stop();
            MM.KillAll();

            // Resources.
            _mmTimer.Stop();
            _mmTimer.Dispose();
            MM.Dispose();

            // Wait a bit in case there are some lingering events.
            System.Threading.Thread.Sleep(100);

            if (disposing)
            {
                components?.Dispose();
            }

            base.Dispose(disposing);
        }
        #endregion

        #region State
        /// <summary>
        /// General state machine.
        /// </summary>
        void UpdateState(Event @event)
        {
            // Unhook. TODO1 better??
            btnPlay.CheckedChanged -= Play_Click;

            switch (@event, _state)
            {
                case (Event.Stop, _):
                    btnPlay.Checked = false;
                    Stop();
                    break;

                case (Event.Play, _):
                    btnPlay.Checked = true;
                    Play();
                    break;

                case (Event.Rewind, _):
                    Rewind();
                    break;

                case (Event.Complete, _):
                    Rewind();
                    if (btnLoop.Checked)
                    {
                        btnPlay.Checked = true;
                        Play();
                    }
                    else
                    {
                        btnPlay.Checked = false;
                        Stop();
                    }
                    break;

                case (_, _):
                    _state = RunState.Error;
                    _logger.Error("Well, that shouldn't happen!");
                    break;
            }

            // Rehook.
            btnPlay.CheckedChanged += Play_Click;
        }

        /// <summary>
        /// Play button handler.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void Play_Click(object? sender, EventArgs e)
        {
            UpdateState(btnPlay.Checked ? Event.Play : Event.Stop);
        }
        #endregion

        #region File handling
        /// <summary>
        /// Common file opener.
        /// </summary>
        /// <param name="fn">The file to open.</param>
        /// <returns>Status.</returns>
        public bool OpenFile(string fn)
        {
            bool ok = true;
            UpdateState(Event.Stop);

            _logger.Info($"Opening file: {fn}");

            try
            {
                if (!File.Exists(fn))
                {
                    throw new InvalidOperationException($"Invalid file: {fn}");
                }

                var ext = Path.GetExtension(fn).ToLower();
                if (!MidiDataFile.MIDI_FILE_TYPES.Contains(ext) && !MidiDataFile.STYLE_FILE_TYPES.Contains(ext))
                {
                    throw new InvalidOperationException($"Invalid file type: {fn}");
                }

                using (new WaitCursor())
                {
                    // Reset stuff.
                    cmbDrumChannel.SelectedIndex = _drumChannel - 1;
                    _mdata = new MidiDataFile();

                    // Process the file.
                    _mdata.Read(fn);

                    // Init new stuff with contents of file/pattern.
                    lbPatterns.Items.Clear();
                    var pnames = _mdata.GetPatternNames();

                    if (pnames.Any())
                    {
                        pnames.ForEach(pn => { lbPatterns.Items.Add(pn); });
                    }
                    else
                    {
                        throw new InvalidOperationException($"Invalid file: {fn}");
                    }

                    Rewind();

                    // Default to first.
                    lbPatterns.SelectedIndex = 0;
                    Patterns_SelectedIndexChanged(null, new());

                    ExportMidiMenuItem.Enabled = true; // _mdata.StyleName != "";

                    // All good so far.
                    _fn = fn;
                    _settings.UpdateMru(fn);

                    if (_settings.Autoplay)
                    {
                        UpdateState(Event.Rewind);
                        UpdateState(Event.Play);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"Couldn't open the file: {fn} because: {ex.Message}");
                _fn = "";
                ok = false;
            }

            SetText();
            btnPlay.Enabled = ok;

            return ok;
        }

        /// <summary>
        /// Initialize tree from user settings.
        /// </summary>
        void InitNavigator()
        {
            try
            {
                ftree.InitTree();
            }
            catch (DirectoryNotFoundException)
            {
                _logger.Warn("No tree directories");
            }
        }

        /// <summary>
        /// Tree has selected a file to play.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="fn"></param>
        void Navigator_FileSelected(object? sender, string fn)
        {
            OpenFile(fn);
        }

        /// <summary>
        /// Organize the file menu item drop down.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void File_DropDownOpening(object? sender, EventArgs e)
        {
            RecentMenuItem.DropDownItems.Clear();
            _settings.RecentFiles.ForEach(f =>
            {
                ToolStripMenuItem menuItem = new(f, null, new EventHandler(Recent_Click));
                RecentMenuItem.DropDownItems.Add(menuItem);
            });
        }

        /// <summary>
        /// The user has asked to open a recent file.
        /// </summary>
        void Recent_Click(object? sender, EventArgs e)
        {
            if (sender is not null)
            {
                string fn = sender.ToString()!;
                OpenFile(fn);
            }
        }

        /// <summary>
        /// Allows the user to select an audio clip or midi from file system.
        /// </summary>
        void Open_Click(object? sender, EventArgs e)
        {
            var fileTypes = $"Midi Files|{MidiDataFile.MIDI_FILE_TYPES}|Style Files|{MidiDataFile.STYLE_FILE_TYPES}";
            using OpenFileDialog openDlg = new()
            {
                Filter = fileTypes,
                Title = "Select a file"
            };

            if (openDlg.ShowDialog() == DialogResult.OK && openDlg.FileName != _fn)
            {
                OpenFile(openDlg.FileName);
                _fn = openDlg.FileName;
            }
        }
        #endregion

        #region Play functions
        /// <summary>
        /// 
        /// </summary>
        public void Play()
        {
            _mmTimer.Start();
            _state = RunState.Playing;
        }

        /// <summary>
        /// 
        /// </summary>
        public void Stop()
        {
            _mmTimer.Stop();
            MM.KillAll();
            _state = RunState.Stopped;
        }

        /// <summary>
        /// 
        /// </summary>
        public void Rewind()
        {
            timeBar.Rewind();
            // no change to _state
        }
        #endregion

        #region Midi send
        /// <summary>
        /// Multimedia timer callback. Synchronously outputs the next midi events.
        /// </summary>
        void MmTimerCallback(double totalElapsed, double periodElapsed)
        {
            try
            {
                // Bump time. Check for end of play.
                if (DoNextStep())
                {
                    this.InvokeIfRequired(_ => { UpdateState(Event.Complete); });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message);
            }
        }

        /// <summary>
        /// Synchronously outputs the next midi events. Does solo/mute.
        /// This is running on the background thread.
        /// </summary>
        /// <returns>True if sequence completed.</returns>
        public bool DoNextStep()
        {
            // Process each output.
            foreach (var mout in MM.GetOutputs())
            {
                // Process any sequence steps.
                var playEvents = _outputEvents[mout].Where(e => e.When == timeBar.Current);

                foreach (var mevt in playEvents)
                {
                    switch (mevt)
                    {
                        case NoteOn evt:
                            // Adjust volume.
                            evt.Velocity = MathUtils.Constrain((int)(evt.Velocity * mout.VolumeDelta * sldVolume.Value), 0, MidiDefs.MAX_MIDI);
                            // Adjust output.
                            evt.MidiChannel = evt.MidiChannel == _drumChannel ? MidiDefs.DEFAULT_DRUM_CHANNEL : evt.MidiChannel;
                            mout.Send(evt);
                            break;

                        case NoteOff evt:
                            // Adjust output.
                            evt.MidiChannel = evt.MidiChannel == _drumChannel ? MidiDefs.DEFAULT_DRUM_CHANNEL : evt.MidiChannel;
                            mout.Send(evt);
                            break;

                        default:
                            // Everything else as is.
                            mout.Send(mevt);
                            break;
                    }
                }
            }

            // Bump time. Check for end of play.
            bool done = !timeBar.Increment();

            return done;
        }
        #endregion

        #region UI event handlers
        /// <summary>
        /// Do some global key handling. Space bar is used for stop/start playing.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Space:
                    // Toggle.
                    UpdateState(btnPlay.Checked ? Event.Stop : Event.Play);
                    //UpdateState(btnPlay.Checked ? ExplorerState.Stop : ExplorerState.Play);
                    e.Handled = true;
                    break;
            }

            base.OnKeyDown(e);
        }

        /// <summary>
        /// All about me.
        /// </summary>
        void About_Click(object? sender, EventArgs e)
        {
            // dev
            // MM.DumpState().ForEach(l => Console.WriteLine(l));
            // return;

            Tools.ShowReadme("Midifrier");
            tvInfo.Append(string.Join(Environment.NewLine, MidiDefs.GenUserDeviceInfo()));
        }

        /// <summary>
        /// Set UI item enables according to system states.
        /// </summary>
        void UpdateUi()
        {
            btnRewind.Enabled = true;
            btnPlay.Enabled = _mdata.GetPatternNames().Any();

            OpenMenuItem.Enabled = true;
            AboutMenuItem.Enabled = true;
            SettingsMenuItem.Enabled = true;
        }
        #endregion

        #region Process patterns
        /// <summary>
        /// Load the requested pattern, convert units, and create controls.
        /// </summary>
        /// <param name="pattern"></param>
        void LoadPattern(Pattern pattern)
        {
            Stop();
            MM.Reset();
            _outputEvents.Clear();

            // Load the new one.
            if (pattern is null)
            {
                _logger.Error($"Invalid pattern!");
                return;
            }

            // Create the new controls.
            int x = btnClearPatterns.Right + 5;
            int y = btnClearPatterns.Top;

            long maxTick = 0;

            for (int i = 0; i < pattern.Tracks.Count; i++)
            {
                var track = pattern.Tracks[i];

                // Get events for the channels.
                for (int chInd = 0; chInd < track.ChannelStates.Length; chInd++)
                {
                    if (!track.ChannelStates[chInd].HasNotes) continue; // skip empties

                    int chNum = chInd + 1;

                    var midiEvents = track.GetFilteredEvents([chNum]);

                    // Convert native events to internal.
                    List<BaseEvent> chEvents = [];

                    foreach (var mevt in midiEvents)
                    {
                        // Scale time.
                        MusicTime when = new(mevt.AbsoluteTime * MusicTime.SubbeatsPerBeat / _mdata.Header.DeltaTicksPerQuarterNote);
                        maxTick = Math.Max(when.Tick, maxTick);

                        switch (mevt)
                        {
                            case NoteOnEvent onevt:
                                chEvents.Add(new NoteOn(chNum, onevt.NoteNumber, onevt.Velocity, when));
                                break;

                            case NoteEvent nevt:
                                if (nevt.CommandCode == MidiCommandCode.NoteOff)
                                {
                                    chEvents.Add(new NoteOff(chNum, nevt.NoteNumber, when));
                                }
                                else if (nevt.CommandCode == MidiCommandCode.NoteOn)
                                {
                                    chEvents.Add(new NoteOn(chNum, nevt.NoteNumber, nevt.Velocity, when));
                                }
                                break;

                            case PatchChangeEvent pevt:
                                chEvents.Add(new Patch(pevt));
                                break;

                            case ControlChangeEvent ctlevt:
                                chEvents.Add(new Controller(ctlevt));
                                break;

                            default:
                                // As is.
                                chEvents.Add(new Other(chNum, mevt.GetAsShortMessage(), when));
                                break;
                        }
                    }

                    // Make new channel. Attach corresponding events.
                    var mout = MM.OpenMidiOutput(_settings.OutputDevice, chNum, "???");
                    MidiDefs.InstrumentId patchId = (MidiDefs.InstrumentId)Enum.ToObject(typeof(MidiDefs.InstrumentId), pattern.Patches[chNum - 1]);
                    MM.SetPatch(mout, patchId);
                    _outputEvents.Add(mout, chEvents);

                    // Make new control and bind to channel. Note there is no good channel name so use patch.
                    ChannelControl ctrl = new()
                    {
                        Location = new(x, y),
                        BorderStyle = BorderStyle.FixedSingle,
                        Anchor = AnchorStyles.Right | AnchorStyles.Top,
                        DrawColor = _settings.DrawColor,
                        Volume = 1.0,
                        Info1 = $"M{chNum} {patchId}",
                        Info2 = $"{patchId} ({(int)patchId}){Environment.NewLine}{mout}"
                    };
                    //control.InfoClick += ChannelControl_InfoClick;
                    MM.Bind(mout, ctrl);

                    // Adjust positioning.
                    if (chInd == 5)
                    {
                        y = btnClearPatterns.Top;
                        x = ctrl.Right + 5;
                    }
                    else
                    {
                        y += ctrl.Height + 5;
                    }
                }
            }

            // Set timer.
            sldBPM.Value = pattern.Tempo;

            // Update bar.
            // Sections. 256 ticks = 32 beats = 8 bars
            Dictionary<MusicTime, string> sectInfo = [];
            sectInfo.Add(new(0), "");
            sectInfo.Add(new(maxTick), "");

            timeBar.InitSectionInfo(sectInfo);
            timeBar.Current.Reset();
            timeBar.Invalidate();
        }

        /// <summary>
        /// Load pattern selection.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void Patterns_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (lbPatterns.SelectedItem is not null)
            {
                var pattern = _mdata.GetPattern(lbPatterns.SelectedItem.ToString()!);

                LoadPattern(pattern!);

                Rewind();

                if (_settings.Autoplay)
                {
                    Play();
                }
            }
        }

        /// <summary>
        /// Pattern selection.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void AllOrNone_Click(object? sender, EventArgs e)
        {
            bool check = sender == btnAllPatterns;
            for (int i = 0; i < lbPatterns.Items.Count; i++)
            {
                lbPatterns.SetItemChecked(i, check);
            }
        }
        #endregion

        #region Drum channel
        /// <summary>
        /// User changed the drum channel.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void DrumChannel_SelectedIndexChanged(object? sender, EventArgs e)
        {
            _drumChannel = cmbDrumChannel.SelectedIndex + 1;
        }
        #endregion

        #region Export
        /// <summary>
        /// Export current file to human readable or midi.
        /// </summary>
        void Export_Click(object? sender, EventArgs e)
        {
            var stext = ((ToolStripMenuItem)sender!).Text ?? "no text";

            try
            {
                // Get selected patterns.
                List<string> patternNames = [];
                if (lbPatterns.Items.Count == 1)
                {
                    patternNames.Add(lbPatterns.Items[0].ToString()!);
                }
                else if (lbPatterns.CheckedItems.Count > 0)
                {
                    foreach (var p in lbPatterns.CheckedItems)
                    {
                        patternNames.Add(p.ToString()!);
                    }
                }
                else
                {
                    _logger.Warn("Please select at least one pattern");
                    return;
                }

                // Get selected channels.
                List<int> channelNumbers = [.. MM.GetOutputs().
                    Where(o => o.Selected).
                    Select(o => o.MidiChannel)];

                // Selected patterns.
                foreach (var p in patternNames)
                {
                    var pattern = _mdata.GetPattern(p);

                    switch (stext.ToLower())
                    {
                        case "export csv":
                            {
                                var newfn = MakeExportFileName(_settings.ExportFolder, _mdata.FileName, pattern.Name, "csv");
                                MidiExport.ExportCsv(newfn, pattern, channelNumbers, _mdata.Header);
                                _logger.Info($"Exported to {newfn}");
                            }
                            break;

                        case "export midi":
                            {
                                var newfn = MakeExportFileName(_settings.ExportFolder, _mdata.FileName, pattern.Name, "mid");
                                MidiExport.ExportMidi(newfn, pattern, channelNumbers, _mdata.Header);
                                _logger.Info($"Export midi to {newfn}");
                            }
                            break;

                        case "export text":
                            {
                                var newfn = MakeExportFileName(_settings.ExportFolder, _mdata.FileName, pattern.Name, "txt");
                                MidiExport.ExportText(newfn, pattern, channelNumbers, _mdata.Header);
                                _logger.Info($"Export midi to {newfn}");
                            }
                            break;

                        default:
                            _logger.Error($"Ooops: {stext}");
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"{ex.Message}");
            }
        }

        /// <summary>
        /// Dump current file to text.
        /// </summary>
        void DumpClick(object sender, System.EventArgs e)
        {
            var dumpfn = MakeExportFileName(_settings.ExportFolder, _mdata.FileName, "_dump", "txt");
            var t = MidiExport.Dump(_mdata.FileName);
            File.WriteAllLines(dumpfn, t);
            _logger.Info($"Dump to {dumpfn}");
        }

        /// <summary>
        /// Create a new clean filename for export. Creates path if it doesn't exist.
        /// </summary>
        /// <param name="path">Export path</param>
        /// <param name="baseFn">Root of the new file name</param>
        /// <param name="mod">Modifier</param>
        /// <param name="ext">File extension</param>
        /// <returns></returns>
        string MakeExportFileName(string path, string baseFn, string mod, string ext)
        {
            string name = Path.GetFileNameWithoutExtension(baseFn);

            // Clean the file name.
            name = name.Replace('.', '_').Replace(' ', '_');
            mod = mod == "" ? "default" : mod.Replace(' ', '_');
            var newfn = Path.Join(path, $"{name}_{mod}.{ext}");
            return newfn;
        }
        #endregion

        #region User settings
        /// <summary>
        /// Edit the common options in a property grid.
        /// </summary>
        void Settings_Click(object? sender, EventArgs e)
        {
            var changes = SettingsEditor.Edit(_settings, "User Settings", 500);

            // Detect changes of interest.
            bool navChange = false;
            bool restart = false;

            foreach (var (name, cat) in changes)
            {
                switch (name)
                {
                    case "OutputDevice":
                    case "DrawColor":
                    case "TempoResolution":
                    case "FileLogLevel":
                    case "NotifLogLevel":
                        restart = true;
                        break;

                    case "RootDirs":
                    case "IgnoreDirs":
                        navChange = true;
                        break;

                    default:
                        break;
                }
            }

            if (restart)
            {
                MessageBox.Show("Restart required for device changes to take effect");
            }

            if (navChange)
            {
                InitNavigator();
            }

            SaveSettings();
        }

        /// <summary>
        /// Collect and save user settings.
        /// </summary>
        void SaveSettings()
        {
            _settings.FormGeometry = new Rectangle(Location.X, Location.Y, Width, Height);
            _settings.Autoplay = btnAutoplay.Checked;
            _settings.Loop = btnLoop.Checked;
            _settings.TempoResolution = (int)sldBPM.Resolution;
            _settings.SplitterPosition = ftree.SplitterPosition;

            _settings.Volume = sldVolume.Value;

            _settings.Save();
        }
        #endregion

        #region Misc functions
        /// <summary>
        /// Show log events.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        void LogMessage(object? sender, LogMessageEventArgs e)
        {
            // Usually come from a different thread.
            if (IsHandleCreated)
            {
                this.InvokeIfRequired(_ => { tvInfo.Append($"{e.Message}"); });
            }
        }

        /// <summary>
        /// Convert tempo to period and set mm timer accordingly.
        /// </summary>
        void SetTimer()
        {
            double secPerBeat = 60.0 / sldBPM.Value;
            double msecPerT = 1000 * secPerBeat / MusicTime.SubbeatsPerBeat;
            _mmTimer.SetTimer(msecPerT > 1.0 ? (int)Math.Round(msecPerT) : 1, MmTimerCallback);
        }

        /// <summary>
        /// Utility for header.
        /// </summary>
        void SetText()
        {
            var s = _fn == "" ? "No file loaded" : _fn;
            Text = $"Midifrier {MiscUtils.GetVersionString()} - {s}";
        }
        #endregion
    }
}
