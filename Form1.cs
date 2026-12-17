using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MP3toMP4
{
    public partial class Form1 : Form
    {
        private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"];
        private static readonly string[] VideoExtensions = [".mp4", ".mov", ".avi", ".mkv", ".webm", ".m4v"];

        // Open-dialog filter for images/videos, built from the lists above so it can't drift from them
        private static readonly string ImageVideoFilter = BuildImageVideoFilter();

        private static string BuildImageVideoFilter()
        {
            static string Entry(string name, IEnumerable<string> exts)
            {
                string patterns = string.Join(";", exts.Select(e => "*" + e));
                return $"{name} ({patterns})|{patterns}";
            }
            return string.Join("|",
                Entry("Image or video files", ImageExtensions.Concat(VideoExtensions)),
                Entry("Image files", ImageExtensions),
                Entry("Video files", VideoExtensions),
                "All files (*.*)|*.*");
        }

        private static bool IsVideoFile(string path) =>
            VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

        // Settings > Default Output Format = "MKV When Converting from a Lossless Format" suggests MKV for these
        private static readonly string[] LosslessAudioExtensions = [".wav", ".flac", ".aiff", ".aif"];

        // The output file's extension decides the format: .mkv = MKV, otherwise MP4
        private static bool IsMkv(string outputPath) =>
            Path.GetExtension(outputPath).Equals(".mkv", StringComparison.OrdinalIgnoreCase);

        // Moves the MP4 index to the front so playback can start before the whole file is loaded.
        // It's an MP4-only muxer option, so MKV gets nothing.
        private static string FastStartOption(string outputPath) =>
            IsMkv(outputPath) ? "" : "-movflags +faststart";

        private static readonly string SettingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SweWolfSoftware", "MP3toMP4", "settings.json");

        private record ImageSegment(string FilePath, TimeSpan Duration);

        /// <summary>
        /// Effects for Multiple Images/Videos. <paramref name="Transition"/> is "none", "random" or
        /// the xfade name of the transition used for every switch; <paramref name="TransitionSeconds"/>
        /// is the total length of one transition; <paramref name="SlowZoom"/> zooms in on every image.
        /// </summary>
        private record ImageEffects(string Transition, double TransitionSeconds, bool SlowZoom);

        // The transitions of FFmpeg's xfade filter, grouped for the two Transition lists.
        // Each entry: the text in the second list and the xfade name (also what is saved).
        private static readonly (string Type, (string Label, string Id)[] Variants)[] TransitionTypes =
        [
            ("Fade",
            [
                ("Crossfade", "fade"), ("Fast Fade", "fadefast"), ("Slow Fade", "fadeslow"),
                ("Through Black", "fadeblack"), ("Through White", "fadewhite"), ("Through Gray", "fadegrays"),
                ("Dissolve", "dissolve"),
            ]),
            ("Wipe",
            [
                ("Left", "wipeleft"), ("Right", "wiperight"), ("Up", "wipeup"), ("Down", "wipedown"),
                ("Top Left", "wipetl"), ("Top Right", "wipetr"), ("Bottom Left", "wipebl"), ("Bottom Right", "wipebr"),
            ]),
            ("Diagonal Wipe",
            [
                ("Top Left", "diagtl"), ("Top Right", "diagtr"), ("Bottom Left", "diagbl"), ("Bottom Right", "diagbr"),
            ]),
            ("Soft Wipe",
            [
                ("Left", "smoothleft"), ("Right", "smoothright"), ("Up", "smoothup"), ("Down", "smoothdown"),
            ]),
            ("Slide",
            [
                ("Left", "slideleft"), ("Right", "slideright"), ("Up", "slideup"), ("Down", "slidedown"),
            ]),
            ("Cover",
            [
                ("Left", "coverleft"), ("Right", "coverright"), ("Up", "coverup"), ("Down", "coverdown"),
            ]),
            ("Reveal",
            [
                ("Left", "revealleft"), ("Right", "revealright"), ("Up", "revealup"), ("Down", "revealdown"),
            ]),
            ("Shape",
            [
                ("Circle Open", "circleopen"), ("Circle Close", "circleclose"), ("Circle Crop", "circlecrop"),
                ("Rectangle Crop", "rectcrop"), ("Radial", "radial"),
            ]),
            ("Doors",
            [
                ("Vertical Open", "vertopen"), ("Vertical Close", "vertclose"),
                ("Horizontal Open", "horzopen"), ("Horizontal Close", "horzclose"),
            ]),
            ("Slices",
            [
                ("Horizontal Left", "hlslice"), ("Horizontal Right", "hrslice"),
                ("Vertical Up", "vuslice"), ("Vertical Down", "vdslice"),
            ]),
            ("Wind",
            [
                ("Horizontal Left", "hlwind"), ("Horizontal Right", "hrwind"),
                ("Vertical Up", "vuwind"), ("Vertical Down", "vdwind"),
            ]),
            ("Effect",
            [
                ("Pixelize", "pixelize"), ("Horizontal Blur", "hblur"), ("Distance", "distance"),
                ("Squeeze Horizontal", "squeezeh"), ("Squeeze Vertical", "squeezev"), ("Zoom In", "zoomin"),
            ]),
        ];

        private static IEnumerable<string> AllTransitionIds =>
            TransitionTypes.SelectMany(t => t.Variants.Select(v => v.Id));

        /// <summary>"Slide, Left" for the xfade name "slideleft" (used in the log).</summary>
        private static string TransitionLabel(string id)
        {
            foreach (var (type, variants) in TransitionTypes)
                foreach (var (label, vid) in variants)
                    if (vid == id) return $"{type}, {label}";
            return id;
        }

        /// <summary>
        /// The xfade name for each switch (switch k goes into segment k + 1): "" is a plain cut.
        /// Random picks a different one for every switch, never the same twice in a row.
        /// </summary>
        private static string[] ResolveTransitions(ImageEffects fx, int switches)
        {
            var result = new string[switches];
            var all = AllTransitionIds.ToArray();
            var rnd = new Random();
            for (int k = 0; k < switches; k++)
            {
                if (fx.Transition == "none") result[k] = "";
                else if (fx.Transition == "random")
                {
                    string pick;
                    do pick = all[rnd.Next(all.Length)]; while (k > 0 && pick == result[k - 1]);
                    result[k] = pick;
                }
                else result[k] = fx.Transition;
            }
            return result;
        }

        // Caption for the app's message boxes (same as the window title)
        internal const string AppTitle = "MP3 to MP4";

        // Pictures pasted from the clipboard or dragged from a web browser. A project or draft can
        // point to them, so they are the user's data: kept under Roaming, like the projects.
        // (Until 2026-11-10 they were written to a folder called "Temp" next to this one; pictures
        // that are still there keep working, the folder is just not written to any more.)
        private static string PicturesFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SweWolfSoftware", "MP3toMP4", "Pictures");

        // Pictures taken out of an audio file's tags ("Use Image from the Audio File"). The app can
        // make them again at any time, so this is a cache: kept under Local, not Roaming.
        private static string ArtworkCacheFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SweWolfSoftware", "MP3toMP4", "ArtworkCache");

        private Process? _ffmpegProcess;
        private bool _cancelRequested;
        private string? _lastLogFile;
        private string? _updateReleasePageUrl;
        private TimeSpan _mp3Length;
        private bool _mp3HasArtwork;
        // The Artist/"Title" text last filled in automatically; while the text box still holds
        // exactly this, the user hasn't edited it and it may be refreshed for a new MP3.
        private string _autoVideoText = "";

        public Form1()
        {
            InitializeComponent();

            StyleManager.ApplyTo(this);   // the text color of the Custom style
            ApplyStyleColors();

            btnBrowseForMp3File.Click += BtnBrowseForMp3File_Click;
            btnBrowsForImageFile.Click += BtnBrowseForImageFile_Click;
            cmdBrowseForMP4File.Click += CmdBrowseForMP4File_Click;
            // "Video File (MP4 or MKV)": the two format names are links that set the file extension
            lnkVideoFile.Links.Clear();   // drops the default link that covers the whole text
            lnkVideoFile.Links.Add(lnkVideoFile.Text.IndexOf("MP4"), 3, ".mp4");
            lnkVideoFile.Links.Add(lnkVideoFile.Text.IndexOf("MKV"), 3, ".mkv");
            lnkVideoFile.LinkClicked += LnkVideoFile_LinkClicked;
            btnConvert.Click += BtnConvert_Click;
            btnClear.Click += BtnClear_Click;
            txtMP3File.TextChanged += TxtMP3File_TextChanged;
            txtMP3File.Leave += (_, _) => UpdateMp3Length();

            txtMP3File.AllowDrop = true;
            cboImageFile.AllowDrop = true;
            txtMP4File.AllowDrop = true;

            txtMP3File.DragEnter += OnDragEnter;
            cboImageFile.DragEnter += OnDragEnter;
            txtMP4File.DragEnter += OnDragEnter;

            txtMP3File.DragDrop += TxtMP3File_DragDrop;
            cboImageFile.DragDrop += CboImageFile_DragDrop;
            txtMP4File.DragDrop += TxtMP4File_DragDrop;

            picImage.AllowDrop = true;
            picImage.DragEnter += OnDragEnter;
            picImage.DragDrop += CboImageFile_DragDrop;

            picImage.SizeMode = PictureBoxSizeMode.Zoom;
            pictureBox2.SizeMode = PictureBoxSizeMode.Zoom;
            // A click on a preview that shows a picture file opens that file (see OpenPreviewFile)
            picImage.MouseMove += (_, _) => UpdatePreviewCursor(picImage, GetSinglePreviewFile());
            picImage.MouseClick += (_, e) => OpenPreviewFile(e, GetSinglePreviewFile());
            pictureBox2.MouseMove += (_, _) => UpdatePreviewCursor(pictureBox2, GetMultiplePreviewFile());
            pictureBox2.MouseClick += (_, e) => OpenPreviewFile(e, GetMultiplePreviewFile());
            cboImageFile.TextChanged += (_, _) =>
            {
                string t = cboImageFile.Text;
                if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
                { cboImageFile.Text = t[1..^1]; return; }
                UpdateSinglePreview();
            };

            radFile.CheckedChanged += RadImageSource_CheckedChanged;
            radBlack.CheckedChanged += RadImageSource_CheckedChanged;
            radText.CheckedChanged += RadImageSource_CheckedChanged;
            label2.Click += (_, _) => radFile.Checked = true;   // radFile has no text of its own
            txtVideoText.TextChanged += (_, _) => UpdateSinglePreview();
            // WinForms quirk: resizing an editable ComboBox selects all its text. Anchored
            // Left|Right, it resizes with the window, so undo that unless the user is in it.
            cboImageFile.SizeChanged += (_, _) => BeginInvoke(() =>
            {
                if (!cboImageFile.Focused) cboImageFile.SelectionLength = 0;
            });
            txtMP4File.TextChanged += (_, _) =>
            {
                string t = txtMP4File.Text;
                if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
                    txtMP4File.Text = t[1..^1];
            };
            cboImageFile.KeyDown += CboImageFile_KeyDown;

            var pasteItem = new ToolStripMenuItem("Paste");
            pasteItem.Click += (_, _) => PasteClipboardImage();
            var ctxMenu = new ContextMenuStrip();
            ctxMenu.Items.Add(pasteItem);
            ctxMenu.Opening += (_, _) => pasteItem.Enabled = Clipboard.ContainsImage() || Clipboard.ContainsText();
            cboImageFile.ContextMenuStrip = ctxMenu;

            chkUseImageFileFromMp3File.CheckedChanged += ChkUseImageFileFromMp3File_CheckedChanged;
            chkTrimToRange.CheckedChanged += ChkTrimToRange_CheckedChanged;
            toolTip.SetToolTip(chkTrimToRange,
                "Unchecked: use the complete file.\n" +
                "Checked: shows Start at/End at (and Fade in/out) fields to trim the file to a specific range.");
            toolTip.SetToolTip(chkLyrics,
                "Copies the lyrics stored in the MP3 file's tags into the video file, so players that " +
                "support it can display them.\n" +
                "The lyrics are not shown in the video itself.\n" +
                "Available only when the MP3 file contains the lyrics tag.");
            ShowToolTipWhenDisabled(chkLyrics);
            string startEndTooltip =
                "Optional - leave blank for the start/end of the file.\n" +
                "Time format: h:mm:ss.f, m:ss, or plain seconds (e.g. 1:23:45, 2:07, 90, 7.5) - '.' or ',' both work for the fraction.\n" +
                "Or a percentage of the MP3 file's length (e.g. 45%).";
            string silenceTooltip =
                "Makes the video this many seconds longer than the audio. The audio is silent during the extra time, " +
                "and the last picture or video in the list is shown for it.\n" +
                "Leave it at 0 for no extra time. Plain seconds, e.g. 5 or 2.5.";
            toolTip.SetToolTip(lblSilenceEnd, silenceTooltip);
            toolTip.SetToolTip(txtSilenceEnd, silenceTooltip);
            toolTip.SetToolTip(txtInputStart, startEndTooltip);
            toolTip.SetToolTip(txtInputEnd, startEndTooltip);

            btnOpenFile.Click += BtnOpenFile_Click;
            // Right-click on Open File: Open With... (the Windows "Open with" dialog)
            var openFileMenu = new ContextMenuStrip();
            openFileMenu.Items.Add("Open With...", null, MenuOpenWith_Click);
            btnOpenFile.ContextMenuStrip = openFileMenu;
            btnOpenFolder.Click += BtnOpenFolder_Click;
            btnOpenLogFile.Click += BtnOpenLogFile_Click;

            btnAdd.Click += BtnAdd_Click;
            btnMoveUp.Click += CmdMoveUp_Click;
            btnMoveDown.Click += CmdMoveDown_Click;
            btnDelete.Click += CmdDelete_Click;

            grdFiles.SelectionChanged += (_, _) => RefreshMultipleState();
            grdFiles.CellValidating += GrdFiles_CellValidating;
            grdFiles.RowsAdded += (_, _) => ScheduleRecalculateDurations();
            grdFiles.RowsRemoved += (_, _) => ScheduleRecalculateDurations();

            colFile.SortMode = DataGridViewColumnSortMode.NotSortable;
            colStart.SortMode = DataGridViewColumnSortMode.NotSortable;
            colDuration.SortMode = DataGridViewColumnSortMode.NotSortable;
            // (the colors of the grid, and the gray of this column, are set by ApplyStyleColors)

            // The last image runs until the end of the audio, so its duration depends on the trim range too
            txtInputStart.TextChanged += (_, _) => ScheduleRecalculateDurations();
            txtInputEnd.TextChanged += (_, _) => ScheduleRecalculateDurations();
            chkTrimToRange.CheckedChanged += (_, _) => ScheduleRecalculateDurations();
            txtSilenceEnd.TextChanged += (_, _) => ScheduleRecalculateDurations();

            grdFiles.AllowDrop = true;
            grdFiles.DragEnter += GrdFiles_DragEnter;
            grdFiles.DragDrop += GrdFiles_DragDrop;
            grdFiles.CellFormatting += GrdFiles_CellFormatting;
            grdFiles.CellParsing += GrdFiles_CellParsing;
            grdFiles.CellEndEdit += GrdFiles_CellEndEdit;
            tabImage.SelectedIndexChanged += TabImage_SelectedIndexChanged;
            UpdateMultipleButtons();

            toolTip.SetToolTip(cboVideoQuality,
                "Standard: 1280 pixels wide (720p for a 16:9 picture), the smallest and fastest.\n" +
                "High: 2560x1440 (1440p) at a higher encoder quality, which takes longer. YouTube " +
                "treats uploads of 1440p and up better, so a picture looks sharper there when its " +
                "quality is set to Auto. A picture that isn't 16:9 is not stretched: black bars are added.");
            cboVideoQuality.SelectedIndex = 0;

            // Effects (Multiple Images/Videos tab)
            string transitionTip =
                "What happens where one image or video is replaced by the next. It is the same for every switch.\n" +
                "None: an immediate cut.\n" +
                "Choose a type in the first list and the exact variant (for example Left or Right) in the second.\n" +
                "Fade > Through Black: the first one fades out to black and the next one fades in from black.\n" +
                "Random: a different transition for every switch.";
            toolTip.SetToolTip(cboTransition, transitionTip);
            toolTip.SetToolTip(cboTransitionVariant, transitionTip);
            toolTip.SetToolTip(lblTransition, transitionTip);
            string transitionLengthTip =
                "The total time of one transition. The two pictures overlap during this time, centered on the " +
                "Start Time of the new one, so every picture still appears when the list says. The audio is not " +
                "affected. 0.5 seconds is quick but clearly visible.";
            toolTip.SetToolTip(numTransitionSeconds, transitionLengthTip);
            toolTip.SetToolTip(lblTransitionLength, transitionLengthTip);
            toolTip.SetToolTip(chkSlowZoom,
                "Every image starts at its normal size and zooms in slowly (to 110%) for as long as it is shown.\n" +
                "Videos are not zoomed. The conversion takes longer with this option.");
            cboTransition.Items.Add("None");
            foreach (var (type, _) in TransitionTypes) cboTransition.Items.Add(type);
            cboTransition.Items.Add("Random");
            cboTransition.SelectedIndexChanged += (_, _) => FillTransitionVariants();
            cboTransition.SelectedIndex = 0;

            chkLyrics.Enabled = false;
            LoadSettings();
            InitProjects();

            // Start argument: a project file (opened once the window is shown) or an audio file
            string[] args = StyleManager.StartArguments;
            if (args.Length > 1 && File.Exists(args[1]))
            {
                if (ProjectFiles.LooksLikeJson(args[1]))
                    _startupProject = args[1];
                else
                {
                    txtMP3File.Text = args[1];
                    PopulateImageCombo(args[1]);
                    UpdateMp3Length();
                }
            }
        }

        /// <summary>The Clear button does the same as File > New Project.</summary>
        private void BtnClear_Click(object? sender, EventArgs e) => NewProject();

        /// <summary>Resets every field to how it looks when the window is first opened.</summary>
        private void ResetFields()
        {
            // Clearing the MP3 path also clears the image combo items and the image/lyrics checkboxes
            txtMP3File.Text = "";
            lblLength.Text = "";
            cboImageFile.Text = "";
            radFile.Checked = true;
            txtVideoText.Text = "";
            _autoVideoText = "";

            chkTrimToRange.Checked = false;
            txtInputStart.Text = "";
            txtInputEnd.Text = "";
            txtFadeInLength.Text = "0";
            txtFadeOutLength.Text = "0";
            txtSilenceEnd.Text = "0";

            grdFiles.CancelEdit();
            grdFiles.Rows.Clear();
            RefreshMultipleState();
            tabImage.SelectedIndex = 0;

            txtMP4File.Text = "";

            progressBar.Value = 0;
            lblEstimatedRemaining.Text = "Estimated remaining time: —";

            btnOpenFile.Enabled = false;
            btnOpenLogFile.Enabled = false;

            _lastLogFile = null;
        }

        private void BtnBrowseForMp3File_Click(object? sender, EventArgs e)
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Select Audio File",
                Filter = "Audio files (*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma;*.aiff;*.aif)|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma;*.aiff;*.aif|" +
                         "MP3 files (*.mp3)|*.mp3|" +
                         "FLAC files (*.flac)|*.flac|" +
                         "WAV files (*.wav)|*.wav|" +
                         "All files (*.*)|*.*",
                // Start in the folder of the file that is already filled in (else Windows decides)
                InitialDirectory = GetBrowseFolder(txtMP3File.Text) ?? ""
            };

            if (dlg.ShowDialog() != DialogResult.OK) return;

            txtMP3File.Text = dlg.FileName;
            PopulateImageCombo(dlg.FileName);
            UpdateMp3Length();
        }

        private void BtnBrowseForImageFile_Click(object? sender, EventArgs e)
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Select image or video file",
                Filter = ImageVideoFilter,
                InitialDirectory = GetBrowseFolder(cboImageFile.Text) ?? GetBrowseFolder(txtMP3File.Text) ?? ""
            };

            if (dlg.ShowDialog() != DialogResult.OK) return;

            cboImageFile.Text = dlg.FileName;
        }

        /// <summary>
        /// The folder of a typed or selected file, if that folder exists; otherwise null.
        /// Used to start a browse dialog where the user's files are.
        /// </summary>
        private static string? GetBrowseFolder(string path)
        {
            try
            {
                path = path.Trim();
                if (!Path.IsPathFullyQualified(path)) return null;
                string? dir = Path.GetDirectoryName(path);
                return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        private void CmdBrowseForMP4File_Click(object? sender, EventArgs e)
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Save Video File As",
                Filter = "MP4 files (*.mp4)|*.mp4|MKV files (*.mkv)|*.mkv|All files (*.*)|*.*",
                DefaultExt = "mp4",
                OverwritePrompt = false
            };
            // Start in the current file's format, so the dialog doesn't switch it to the other one
            if (IsMkv(txtMP4File.Text.Trim()))
            {
                dlg.FilterIndex = 2;
                dlg.DefaultExt = "mkv";
            }

            if (!string.IsNullOrWhiteSpace(txtMP4File.Text))
                dlg.FileName = txtMP4File.Text;

            if (dlg.ShowDialog() != DialogResult.OK) return;

            txtMP4File.Text = dlg.FileName;
        }

        /// <summary>
        /// Clicking MP4 or MKV in the label switches the video file to that extension.
        /// With an empty field there is nothing to switch.
        /// </summary>
        private void LnkVideoFile_LinkClicked(object? sender, LinkLabelLinkClickedEventArgs e)
        {
            string extension = (string)e.Link!.LinkData!;
            string path = txtMP4File.Text.Trim();
            if (path.Length == 0)
            {
                txtMP4File.Focus();
                return;
            }

            string current = Path.GetExtension(path);
            if (current.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                current.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                path = path[..^current.Length];
            txtMP4File.Text = path + extension;
        }

        private static void OnDragEnter(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true ||
                e.Data?.GetDataPresent("UniformResourceLocatorW") == true ||
                e.Data?.GetDataPresent("UniformResourceLocator") == true)
                e.Effect = DragDropEffects.Copy;
        }

        private void TxtMP3File_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
            txtMP3File.Text = files[0];
            PopulateImageCombo(files[0]);
            UpdateMp3Length();
        }

        private async void CboImageFile_DragDrop(object? sender, DragEventArgs e)
        {
            var data = e.Data;
            if (data == null) return;

            // 1. File dragged from Explorer
            if (data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                cboImageFile.Text = files[0];
                return;
            }

            // Extract all data synchronously BEFORE any await — IDataObject can
            // become invalid once the drop operation unwinds from the call stack
            string? url = null;

            // 2. Direct URL formats (Chrome sets these when dragging an image)
            foreach (string fmt in new[] { "UniformResourceLocatorW", "UniformResourceLocator" })
            {
                if (data.GetData(fmt) is string s)
                {
                    url = s.Trim('\0').Trim();
                    if (!string.IsNullOrEmpty(url)) break;
                }
            }

            // 3. Fallback: parse src from the HTML Chrome puts on the drag object
            if (string.IsNullOrEmpty(url))
            {
                foreach (string fmt in new[] { "HTML Format", "text/html" })
                {
                    if (data.GetData(fmt) is string html)
                    {
                        var m = Regex.Match(html, @"src=""([^""]+\.(jpg|jpeg|png|gif|webp|bmp))", RegexOptions.IgnoreCase);
                        if (m.Success) { url = m.Groups[1].Value; break; }
                    }
                }
            }

            // 4. Nothing recognised — show diagnostic so we can identify the format
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                string available = string.Join("\n", data.GetFormats());
                MessageBox.Show($"No image URL found in drag data.\n\nAvailable formats:\n{available}",
                    AppTitle + " – drag diagnostic", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await DownloadImageToTempAsync(url);
        }

        private async Task DownloadImageToTempAsync(string url)
        {
            try
            {
                using var client = new HttpClient();
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
                var bytes = await client.GetByteArrayAsync(url);

                string ext = Path.GetExtension(new Uri(url).LocalPath).ToLowerInvariant();
                if (!ImageExtensions.Contains(ext)) ext = ".jpg";

                string tempDir = PicturesFolder;
                Directory.CreateDirectory(tempDir);

                string tempFile = Path.Combine(tempDir, $"drag_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
                await File.WriteAllBytesAsync(tempFile, bytes);

                cboImageFile.Text = tempFile;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not download image:\n{ex.Message}",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void TxtMP4File_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
            txtMP4File.Text = files[0];
        }

        private void CboImageFile_KeyDown(object? sender, KeyEventArgs e)
        {
            if (!e.Control || e.KeyCode != Keys.V || !Clipboard.ContainsImage()) return;

            e.Handled = true;
            e.SuppressKeyPress = true;
            PasteClipboardImage();
        }

        private void PasteClipboardImage()
        {
            if (Clipboard.ContainsImage())
            {
                using var img = Clipboard.GetImage();
                if (img == null) return;

                string tempDir = PicturesFolder;
                Directory.CreateDirectory(tempDir);

                string tempFile = Path.Combine(tempDir, $"paste_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                img.Save(tempFile, System.Drawing.Imaging.ImageFormat.Png);
                cboImageFile.Text = tempFile;
            }
            else if (Clipboard.ContainsText())
            {
                cboImageFile.Text = Clipboard.GetText();
            }
        }

        private void LoadImagePreview(string path, PictureBox target)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                target.Image = null;
                return;
            }
            try
            {
                target.Image?.Dispose();

                byte[] bytes = File.ReadAllBytes(path);
                try
                {
                    using var ms = new MemoryStream(bytes);
                    target.Image = Image.FromStream(ms);
                }
                catch (Exception)
                {
                    // GDI+ can't read WebP. WPF's WIC decoder can, and it goes by the content of the file,
                    // not its extension, so a WebP picture that a web browser saved as .jpg works too.
                    target.Image = DecodeWithWpf(bytes);
                }
            }
            catch
            {
                target.Image = null;
            }
        }

        /// <summary>A picture that GDI+ can't read (WebP), decoded by WPF. Throws if WPF can't read it either.</summary>
        private static Bitmap DecodeWithWpf(byte[] bytes)
        {
            using var input = new MemoryStream(bytes);
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bi.StreamSource = input;
            bi.EndInit();

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bi));
            using var png = new MemoryStream();
            encoder.Save(png);
            png.Position = 0;
            using var decoded = new Bitmap(png);
            return new Bitmap(decoded);   // a copy: it does not depend on the stream
        }

        /// <summary>The picture file shown in the single-image preview; null when it shows no file (e.g. Text mode).</summary>
        private string? GetSinglePreviewFile()
        {
            if (!radFile.Checked || picImage.Image == null) return null;
            string path = cboImageFile.Text.Trim();
            return File.Exists(path) ? path : null;
        }

        /// <summary>The picture file shown in the preview of the Multiple Images tab, or null.</summary>
        private string? GetMultiplePreviewFile()
        {
            if (pictureBox2.Image == null) return null;
            string? path = grdFiles.CurrentRow?.Cells[colFile.Index].Value?.ToString()?.Trim();
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? path : null;
        }

        /// <summary>Hand cursor and tooltip while the mouse is over a preview that can be clicked.</summary>
        private void UpdatePreviewCursor(PictureBox preview, string? file)
        {
            preview.Cursor = file != null ? Cursors.Hand : Cursors.Default;
            toolTip.SetToolTip(preview, file != null ? "Click to open the picture" : "");
        }

        private static void OpenPreviewFile(MouseEventArgs e, string? file)
        {
            if (e.Button != MouseButtons.Left || file == null) return;
            try
            {
                FolderOpener.OpenFile(file);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open the file.\n\n{ex.Message}", AppTitle,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// The suggested output file for an MP3: same name with .mp4 or .mkv (Settings > Default
        /// Output Format), in the default output folder from Settings, or next to the MP3 if no
        /// default folder is set.
        /// </summary>
        private static string DefaultOutputPath(string mp3)
        {
            bool mkv = AppSettings.DefaultOutputFormat switch
            {
                "MKV" => true,
                "MKV for Lossless" => LosslessAudioExtensions.Contains(Path.GetExtension(mp3).ToLowerInvariant()),
                _ => false
            };
            string extension = mkv ? ".mkv" : ".mp4";

            string folder = AppSettings.DefaultOutputFolder;
            if (string.IsNullOrEmpty(folder))
                return Path.ChangeExtension(mp3, extension);

            return Path.Combine(folder, Path.GetFileNameWithoutExtension(mp3) + extension);
        }

        private void TxtMP3File_TextChanged(object? sender, EventArgs e)
        {
            // Strip surrounding quotes (Windows Explorer copies paths with quotes)
            string text = txtMP3File.Text;
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            {
                txtMP3File.Text = text[1..^1]; // fires TextChanged again; let that call do the work
                return;
            }

            string mp3 = text.Trim();
            if (!string.IsNullOrEmpty(mp3))
                txtMP4File.Text = DefaultOutputPath(mp3);

            if (File.Exists(mp3))
                PopulateImageCombo(mp3);
            else
            {
                cboImageFile.Items.Clear();
                _mp3HasArtwork = false;
                chkUseImageFileFromMp3File.Checked = false;
                chkLyrics.Enabled = false;
                chkLyrics.Checked = false;
            }
            UpdateImageSourceState();
            RefreshDefaultVideoText();
        }

        private void PopulateImageCombo(string mp3Path)
        {
            cboImageFile.Items.Clear();
            _mp3HasArtwork = false;
            chkUseImageFileFromMp3File.Checked = false;
            chkLyrics.Enabled = false;
            chkLyrics.Checked = false;

            var dir = Path.GetDirectoryName(mp3Path);
            var baseName = Path.GetFileNameWithoutExtension(mp3Path);

            if (string.IsNullOrEmpty(dir)) return;

            var matches = Directory.GetFiles(dir)
                .Where(f => Path.GetFileNameWithoutExtension(f).Equals(baseName, StringComparison.OrdinalIgnoreCase)
                         && ImageExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToArray();

            foreach (var match in matches)
                cboImageFile.Items.Add(match);

            if (matches.Length > 0)
                cboImageFile.SelectedIndex = 0;

            // Enable checkboxes based on what the MP3 contains
            _mp3HasArtwork = HasEmbeddedArtwork(mp3Path);
            chkLyrics.Enabled = HasLyrics(mp3Path);
            UpdateImageSourceState();
        }

        private static bool HasEmbeddedArtwork(string mp3Path)
        {
            try
            {
                using var file = TagLib.File.Create(mp3Path);
                return file.Tag.Pictures.Length > 0;
            }
            catch { return false; }
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsFile));
                if (doc.RootElement.TryGetProperty("includeLyrics", out var v))
                    chkLyrics.Checked = v.GetBoolean();
                if (doc.RootElement.TryGetProperty("videoQuality", out var q))
                    cboVideoQuality.SelectedIndex = q.GetString() == "High" ? 1 : 0;
                if (doc.RootElement.TryGetProperty("transition", out var tr))
                    SelectTransition(tr.GetString() == "DipToBlack" ? "fadeblack" : tr.GetString() ?? "none");
                if (doc.RootElement.TryGetProperty("transitionSeconds", out var ts)
                    && ts.TryGetDecimal(out decimal secs))
                    numTransitionSeconds.Value = Math.Clamp(secs, numTransitionSeconds.Minimum, numTransitionSeconds.Maximum);
                if (doc.RootElement.TryGetProperty("slowZoom", out var sz))
                    chkSlowZoom.Checked = sz.GetBoolean();
            }
            catch { }
        }

        // The first Transition list holds None, the types in TransitionTypes, and Random
        private bool IsTransitionTypeSelected =>
            cboTransition.SelectedIndex >= 1 && cboTransition.SelectedIndex <= TransitionTypes.Length;

        /// <summary>Fills the second list for the type chosen in the first one.</summary>
        private void FillTransitionVariants()
        {
            cboTransitionVariant.Items.Clear();
            if (IsTransitionTypeSelected)
            {
                foreach (var (label, _) in TransitionTypes[cboTransition.SelectedIndex - 1].Variants)
                    cboTransitionVariant.Items.Add(label);
                cboTransitionVariant.SelectedIndex = 0;
            }
            // The Length box only matters while a transition is chosen
            bool on = cboTransition.SelectedIndex > 0;
            cboTransitionVariant.Enabled = IsTransitionTypeSelected;
            lblTransitionLength.Enabled = on;
            numTransitionSeconds.Enabled = on;
        }

        /// <summary>"none", "random" or the xfade name of the chosen transition.</summary>
        private string GetTransitionId()
        {
            if (cboTransition.SelectedIndex <= 0) return "none";
            if (!IsTransitionTypeSelected) return "random";
            int v = Math.Max(0, cboTransitionVariant.SelectedIndex);
            return TransitionTypes[cboTransition.SelectedIndex - 1].Variants[v].Id;
        }

        /// <summary>Selects the two lists for a saved id; an unknown id means None.</summary>
        private void SelectTransition(string id)
        {
            if (id == "random") { cboTransition.SelectedIndex = cboTransition.Items.Count - 1; return; }
            for (int t = 0; t < TransitionTypes.Length; t++)
            {
                int v = Array.FindIndex(TransitionTypes[t].Variants, x => x.Id == id);
                if (v < 0) continue;
                cboTransition.SelectedIndex = t + 1;   // fills the second list
                cboTransitionVariant.SelectedIndex = v;
                return;
            }
            cboTransition.SelectedIndex = 0;
        }

        /// <summary>The effects chosen on the Multiple Images/Videos tab.</summary>
        private ImageEffects GetEffects() => new(
            GetTransitionId(), (double)numTransitionSeconds.Value, chkSlowZoom.Checked);

        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
                File.WriteAllText(SettingsFile,
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        includeLyrics = chkLyrics.Checked,
                        videoQuality = HighQuality ? "High" : "Standard",
                        transition = GetTransitionId(),
                        transitionSeconds = numTransitionSeconds.Value,
                        slowZoom = chkSlowZoom.Checked,
                    }));
            }
            catch { }
        }

        /// <summary>
        /// WinForms never shows a ToolTip on a disabled control; its mouse moves go to the parent
        /// instead. So show the control's tooltip from the parent while the pointer is over it.
        /// </summary>
        private void ShowToolTipWhenDisabled(Control control)
        {
            Control parent = control.Parent!;
            bool shown = false;
            parent.MouseMove += (_, e) =>
            {
                bool over = !control.Enabled && control.Bounds.Contains(e.Location);
                if (over && !shown)
                {
                    toolTip.Show(toolTip.GetToolTip(control), parent, control.Left, control.Bottom + 4);
                    shown = true;
                }
                else if (!over && shown)
                {
                    toolTip.Hide(parent);
                    shown = false;
                }
            };
            parent.MouseLeave += (_, _) =>
            {
                if (shown) { toolTip.Hide(parent); shown = false; }
            };
        }

        private static bool HasLyrics(string mp3Path)
        {
            try
            {
                using var file = TagLib.File.Create(mp3Path);
                return !string.IsNullOrWhiteSpace(file.Tag.Lyrics);
            }
            catch { return false; }
        }

        // Windows allows 32,767 characters in a command line, including the path of ffmpeg.exe: keep a margin
        private const int MaxFFmpegArgsLength = 30000;

        /// <summary>
        /// MKV output: TagLib cannot write Matroska files, so the lyrics go in through FFmpeg instead, as a
        /// LYRICS tag, by adding a -metadata option just before the output file (always the last argument).
        /// </summary>
        private static string AddLyricsMetadataArg(string ffmpegArgs, string audioPath)
        {
            string? lyrics = null;
            try
            {
                using var src = TagLib.File.Create(audioPath);
                lyrics = src.Tag.Lyrics;
            }
            catch { }
            if (string.IsNullOrWhiteSpace(lyrics)) return ffmpegArgs;

            int outputStart = ffmpegArgs.LastIndexOf('"', ffmpegArgs.Length - 2);   // opening quote of the output path
            if (outputStart < 0 || !ffmpegArgs.EndsWith('"')) return ffmpegArgs;

            return ffmpegArgs.Insert(outputStart, "-metadata " + QuoteWindowsArg("lyrics=" + lyrics) + " ");
        }

        // Quotes one argument for a Windows command line (CommandLineToArgvW rules)
        private static string QuoteWindowsArg(string value)
        {
            var sb = new System.Text.StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
                else sb.Append('\\', backslashes).Append(c);
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        private static void WriteLyricsToMp4(string mp3Path, string mp4Path)
        {
            try
            {
                using var src = TagLib.File.Create(mp3Path);
                string lyrics = src.Tag.Lyrics;
                if (string.IsNullOrWhiteSpace(lyrics)) return;

                using var dst = TagLib.File.Create(mp4Path);
                dst.Tag.Lyrics = lyrics;
                dst.Save();
            }
            catch { }
        }

        private string? ExtractEmbeddedArtwork(string mp3Path)
        {
            try
            {
                using var file = TagLib.File.Create(mp3Path);
                var pic = file.Tag.Pictures.FirstOrDefault();
                if (pic == null) return null;

                string ext = pic.MimeType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/png" => ".png",
                    "image/gif" => ".gif",
                    "image/bmp" => ".bmp",
                    _ => ".jpg"
                };

                string tempDir = ArtworkCacheFolder;
                Directory.CreateDirectory(tempDir);

                string baseName = Path.GetFileNameWithoutExtension(mp3Path);
                string tempFile = Path.Combine(tempDir, $"embedded_{baseName}{ext}");
                File.WriteAllBytes(tempFile, pic.Data.Data);
                return tempFile;
            }
            catch { return null; }
        }

        private void ChkUseImageFileFromMp3File_CheckedChanged(object? sender, EventArgs e)
        {
            UpdateImageSourceState();

            if (!chkUseImageFileFromMp3File.Checked) return;

            string mp3 = txtMP3File.Text.Trim();
            if (string.IsNullOrEmpty(mp3)) return;

            string? tempFile = ExtractEmbeddedArtwork(mp3);
            if (tempFile == null)
            {
                MessageBox.Show("Could not extract artwork from the MP3 file.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                chkUseImageFileFromMp3File.Checked = false;
                return;
            }

            // Add to combo if not already there, then select it
            if (!cboImageFile.Items.Contains(tempFile))
                cboImageFile.Items.Insert(0, tempFile);

            cboImageFile.SelectedItem = tempFile;
        }

        // ----- Single Image tab: Image File / Black Screen / Text -----

        private void RadImageSource_CheckedChanged(object? sender, EventArgs e)
        {
            if (sender is not RadioButton { Checked: true }) return;   // each switch fires twice

            if (radText.Checked && txtVideoText.Text.Trim().Length == 0)
                RefreshDefaultVideoText(force: true);
            UpdateImageSourceState();
        }

        /// <summary>
        /// Enables the controls that belong to the chosen image source. While the MP3's own
        /// artwork is used, every other way of choosing an image is locked too (typing, Browse,
        /// and dropping onto the preview).
        /// </summary>
        private void UpdateImageSourceState()
        {
            bool fileMode = radFile.Checked;
            bool manualImage = fileMode && !chkUseImageFileFromMp3File.Checked;
            cboImageFile.Enabled = manualImage;
            btnBrowsForImageFile.Enabled = manualImage;
            picImage.AllowDrop = manualImage;
            chkUseImageFileFromMp3File.Enabled = fileMode && _mp3HasArtwork;
            txtVideoText.Visible = radText.Checked;
            UpdateSinglePreview();
        }

        private void UpdateSinglePreview()
        {
            var old = picImage.Image;
            if (radFile.Checked)
                LoadImagePreview(cboImageFile.Text.Trim(), picImage);
            else
                picImage.Image = RenderVideoTextPreview(radText.Checked ? GetVideoTextLines() : []);
            if (!ReferenceEquals(old, picImage.Image)) old?.Dispose();
        }

        /// <summary>
        /// Default text for Text mode: contributing artist (album artist if there is none),
        /// then the title in quotes on the next line. The file name stands in for a missing title.
        /// </summary>
        private void RefreshDefaultVideoText(bool force = false)
        {
            string mp3 = txtMP3File.Text.Trim();
            string def = "";
            if (File.Exists(mp3))
            {
                string artist = "", title = "";
                try
                {
                    using var f = TagLib.File.Create(mp3);
                    artist = f.Tag.JoinedPerformers?.Trim() ?? "";   // "Contributing artists" in Explorer
                    if (artist.Length == 0) artist = f.Tag.JoinedAlbumArtists?.Trim() ?? "";
                    title = f.Tag.Title?.Trim() ?? "";
                }
                catch { }
                if (title.Length == 0) title = Path.GetFileNameWithoutExtension(mp3);
                def = artist.Length > 0 ? $"{artist}\r\n\"{title}\"" : $"\"{title}\"";
            }

            // Only replace text the user hasn't edited
            if (force || txtVideoText.Text == _autoVideoText) txtVideoText.Text = def;
            _autoVideoText = def;
        }

        /// <summary>The text box's lines, trimmed, without leading/trailing blank lines.</summary>
        private string[] GetVideoTextLines()
        {
            var lines = txtVideoText.Text.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
            while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return [.. lines];
        }

        private const float VideoTextLineSpacing = 1.3f;

        // Segoe UI ships with every Windows since Vista; Arial is the fallback
        private static readonly (string File, string Family) VideoTextFont =
            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"))
                ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf"), "Segoe UI")
                : (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"), "Arial");

        /// <summary>
        /// Font size and vertical placement shared by the FFmpeg filter and the preview:
        /// the largest size (max 64 px) at which the widest line and the whole block fit
        /// within 90% of the video.
        /// </summary>
        private static (int FontPx, float LineHeight, float Top) LayoutVideoText(string[] lines)
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            int size = 64;
            for (; size > 16; size -= 2)
            {
                using var font = new Font(VideoTextFont.Family, size, GraphicsUnit.Pixel);
                float widest = lines.Max(l => l.Length == 0 ? 0 :
                    g.MeasureString(l, font, PointF.Empty, StringFormat.GenericTypographic).Width);
                if (widest <= VideoWidth * 0.9f && size * VideoTextLineSpacing * lines.Length <= VideoHeight * 0.9f)
                    break;
            }
            float lineHeight = size * VideoTextLineSpacing;
            return (size, lineHeight, (VideoHeight - lineHeight * lines.Length) / 2);
        }

        private static float VideoTextLineY(int line, (int FontPx, float LineHeight, float Top) layout) =>
            layout.Top + line * layout.LineHeight + (layout.LineHeight - layout.FontPx) / 2;

        /// <summary>
        /// One drawtext per line so every line is centred on its own. The text is read from
        /// line{i}.txt files (see <see cref="WriteVideoTextFiles"/>) in FFmpeg's working folder,
        /// which avoids escaping quotes, colons and backslashes in the filter; expansion=none
        /// keeps '%' literal.
        /// </summary>
        private static string BuildDrawTextFilter(string[] lines, bool high)
        {
            // The layout is worked out for 1280x720; High (2560x1440) draws everything twice as big
            int scale = high ? 2 : 1;
            var layout = LayoutVideoText(lines);
            string font = VideoTextFont.File.Replace('\\', '/').Replace(":", "\\:");
            var filters = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                int y = (int)Math.Round(VideoTextLineY(i, layout) * scale);
                filters.Add($"drawtext=fontfile='{font}':textfile='line{i}.txt':expansion=none:" +
                            $"fontcolor=white:fontsize={layout.FontPx * scale}:x=(w-text_w)/2:y={y}");
            }
            return string.Join(",", filters);
        }

        private static string WriteVideoTextFiles(string[] lines)
        {
            string dir = Path.Combine(Path.GetTempPath(), "MP3toMP4", "text_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var utf8NoBom = new System.Text.UTF8Encoding(false);   // a BOM would be drawn as a glyph
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].Length > 0)
                    File.WriteAllText(Path.Combine(dir, $"line{i}.txt"), lines[i], utf8NoBom);
            return dir;
        }

        /// <summary>What the Black Screen / Text video will look like, for the preview box.</summary>
        private static Bitmap RenderVideoTextPreview(string[] lines)
        {
            var bmp = new Bitmap(VideoWidth, VideoHeight);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Black);
            if (lines.Length == 0) return bmp;

            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var layout = LayoutVideoText(lines);
            using var font = new Font(VideoTextFont.Family, layout.FontPx, GraphicsUnit.Pixel);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                float w = g.MeasureString(lines[i], font, PointF.Empty, StringFormat.GenericTypographic).Width;
                g.DrawString(lines[i], font, Brushes.White, (VideoWidth - w) / 2, VideoTextLineY(i, layout),
                             StringFormat.GenericTypographic);
            }
            return bmp;
        }

        private void ChkTrimToRange_CheckedChanged(object? sender, EventArgs e)
        {
            bool show = chkTrimToRange.Checked;
            lblInputStart.Visible = show;
            txtInputStart.Visible = show;
            label4.Visible = show;
            txtInputEnd.Visible = show;
            lblFadeIn.Visible = show;
            txtFadeInLength.Visible = show;
            lblFadeOut.Visible = show;
            txtFadeOutLength.Visible = show;
        }

        // Settings > Optimize Audio For. Quality = 384k, YouTube's recommended stereo upload bitrate:
        // YouTube re-encodes the audio anyway, so every generation of lossy compression before that
        // should lose as little as possible. Smaller File Size = 192k, about half the audio size.
        private static string AacCodec =>
            AppSettings.OptimizeAudioFor == "Smaller File Size" ? "-c:a aac -b:a 192k" : "-c:a aac -b:a 384k";

        /// <summary>
        /// MP4: MP3 and AAC play everywhere inside an MP4, so they're copied untouched. Anything else
        /// (WAV, FLAC, OGG, WMA, ...) is re-encoded to AAC: FFmpeg either refuses it in MP4 (WMA)
        /// or produces files many players can't handle (PCM, Vorbis), and WAV would be ~10x bigger.
        /// MKV holds all of these formats, so there the audio is copied untouched, except that
        /// 16- and 24-bit WAV/AIFF becomes FLAC: the same samples in about half the size.
        /// </summary>
        private static string UntrimmedAudioCodec(string audioPath, string? pcmCodec, bool mkv)
        {
            if (mkv)
                return IsFlacSafePcm(pcmCodec) ? "-c:a flac" : "-c:a copy";

            return Path.GetExtension(audioPath).ToLowerInvariant() is ".mp3" or ".m4a" or ".aac"
                ? "-c:a copy"
                : AacCodec;
        }

        // Trimmed or faded audio has to be re-encoded. MKV is chosen for full quality, so it gets
        // lossless FLAC instead of AAC. PCM that FLAC can't store exactly (32-bit float or integer)
        // stays in its own PCM format.
        private static string ReencodedAudioCodec(string? pcmCodec, bool mkv)
        {
            if (!mkv) return AacCodec;
            return pcmCodec != null && !IsFlacSafePcm(pcmCodec) ? $"-c:a {pcmCodec}" : "-c:a flac";
        }

        // FLAC stores 16- and 24-bit integer samples bit for bit, but not 32-bit float or integer
        private static bool IsFlacSafePcm(string? pcmCodec) =>
            pcmCodec is "pcm_s16le" or "pcm_s16be" or "pcm_s24le" or "pcm_s24be";

        /// <summary>
        /// The FFmpeg codec of an uncompressed WAV/AIFF file (e.g. "pcm_s16le", "pcm_f32le"),
        /// or null for any other file, or if FFprobe can't tell.
        /// </summary>
        private static string? GetPcmCodec(string audioPath)
        {
            if (!LosslessAudioExtensions.Contains(Path.GetExtension(audioPath).ToLowerInvariant()))
                return null;

            string codec = RunFfprobe($"-v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 \"{FfmpegPath(audioPath)}\"");
            return codec.StartsWith("pcm_", StringComparison.Ordinal) ? codec : null;
        }

        private (string InputPrefix, string Codec, string Filter) GetAudioOptions(string mp3Path, bool mkv)
        {
            // Only MKV needs to know the PCM format, so MP4 skips the FFprobe run
            string? pcmCodec = mkv ? GetPcmCodec(mp3Path) : null;

            // Silence at the end needs a filter too, so the audio is re-encoded
            double silence = GetSilenceSeconds();
            bool trimOn = chkTrimToRange.Checked;   // the Start/End/Fade fields are ignored while hidden

            if (!trimOn && silence <= 0)
                return ("", UntrimmedAudioCodec(mp3Path, pcmCodec, mkv), "");

            TimeSpan totalDuration = GetMp3Duration(mp3Path);
            TimeSpan start = default, end = default;
            bool hasStart = trimOn && TryParseRangeValue(txtInputStart.Text, totalDuration, out start);
            bool hasEnd = trimOn && TryParseRangeValue(txtInputEnd.Text, totalDuration, out end);
            double fadeIn = 0, fadeOut = 0;
            if (trimOn)
            {
                TryParseFade(txtFadeInLength.Text, out fadeIn);
                TryParseFade(txtFadeOutLength.Text, out fadeOut);
            }

            bool hasTrim = hasStart || hasEnd;
            bool hasFade = fadeIn > 0 || fadeOut > 0;

            if (!hasTrim && !hasFade && silence <= 0)
                return ("", UntrimmedAudioCodec(mp3Path, pcmCodec, mkv), "");

            // Build the audio filter chain entirely in -af so FFmpeg controls the
            // endpoint precisely.  (Input-side -ss/-to combined with -af and AAC
            // encoding can flush 1–2 extra seconds of buffered frames after the
            // intended end point.)
            var filters = new List<string>();

            if (hasTrim)
            {
                string startArg = hasStart ? $"start={start.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}" : "";
                string endArg = hasEnd ? $"end={end.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}" : "";
                string trimArgs = string.Join(":", new[] { startArg, endArg }.Where(s => s.Length > 0));
                filters.Add($"atrim={trimArgs}");
                filters.Add("asetpts=PTS-STARTPTS");
            }

            if (hasFade)
            {
                TimeSpan effectiveStart = hasStart ? start : TimeSpan.Zero;
                TimeSpan effectiveEnd = hasEnd ? end : totalDuration;
                double effectiveSecs = Math.Max(0, (effectiveEnd - effectiveStart).TotalSeconds);

                if (fadeIn > 0)
                    filters.Add($"afade=t=in:st=0:d={fadeIn.ToString("F3", CultureInfo.InvariantCulture)}");
                if (fadeOut > 0)
                {
                    double st = Math.Max(0, effectiveSecs - fadeOut);
                    filters.Add($"afade=t=out:st={st.ToString("F3", CultureInfo.InvariantCulture)}:d={fadeOut.ToString("F3", CultureInfo.InvariantCulture)}");
                }
            }

            // Silence after the (faded) audio. apad adds exactly this many seconds.
            if (silence > 0)
                filters.Add($"apad=pad_dur={silence.ToString("F3", CultureInfo.InvariantCulture)}");

            string filterArg = $"-af \"{string.Join(",", filters)}\"";
            return ("", ReencodedAudioCodec(pcmCodec, mkv), filterArg);
        }

        /// <summary>
        /// Add Silence at the End (s): how long the video continues after the audio has ended.
        /// 0 when the field is empty or not a positive number (Convert checks that first).
        /// </summary>
        private double GetSilenceSeconds() => TryParseFade(txtSilenceEnd.Text, out double s) ? s : 0;

        private const int MaxSilenceSeconds = 3600;

        /// <summary>The length of the finished video: the audio that is used plus the silence at the end.</summary>
        private TimeSpan GetOutputLength(TimeSpan mp3Length)
        {
            TimeSpan audio = GetEffectiveAudioLength(mp3Length);
            return audio > TimeSpan.Zero ? audio + TimeSpan.FromSeconds(GetSilenceSeconds()) : audio;
        }

        private static bool TryParseFade(string? input, out double seconds)
        {
            seconds = 0;
            if (string.IsNullOrWhiteSpace(input)) return false;
            string normalized = input.Trim().Replace(',', '.');
            if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)) return false;
            if (val <= 0) return false;
            seconds = val;
            return true;
        }

        // End time (seconds) of each grid row while a Multiple Images/Videos conversion runs
        private List<double>? _segmentEnds;

        private void SelectGridRow(int index)
        {
            if (index < 0 || index >= grdFiles.Rows.Count || grdFiles.Rows[index].IsNewRow) return;
            grdFiles.CurrentCell = grdFiles.Rows[index].Cells[colStart.Index];
            // SelectionChanged fires while CurrentRow is still the old row, so refresh the preview now
            RefreshMultipleState();
        }

        private async void BtnConvert_Click(object? sender, EventArgs e)
        {
            SaveSettings();

            string mp3 = txtMP3File.Text.Trim();
            string mp4 = txtMP4File.Text.Trim();
            bool multiMode = tabImage.SelectedTab == tabMultiple;

            // --- Common validation ---
            if (string.IsNullOrEmpty(mp3) || !File.Exists(mp3))
            {
                MessageBox.Show("Please select a valid MP3 file.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (string.IsNullOrEmpty(mp4))
            {
                MessageBox.Show("Please specify an output file.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!mp4.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && !IsMkv(mp4))
            {
                MessageBox.Show("The output file must have the .mp4 or .mkv extension.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtMP4File.Focus();
                return;
            }
            if (GetInvalidPathCharError(mp4) is string pathError)
            {
                MessageBox.Show(pathError, AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtMP4File.Focus();
                return;
            }

            // Add Silence at the End: blank means 0, anything else must be a number of seconds
            string silenceText = txtSilenceEnd.Text.Trim();
            if (silenceText.Length > 0 &&
                !(double.TryParse(silenceText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double silenceValue)
                  && silenceValue >= 0 && silenceValue <= MaxSilenceSeconds))
            {
                MessageBox.Show($"Please enter the silence at the end as a number of seconds from 0 to {MaxSilenceSeconds}, for example 5.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtSilenceEnd.Focus();
                txtSilenceEnd.SelectAll();
                return;
            }

            // A bare file name (no folder) goes next to the audio file, like the grid's file names
            if (!Path.IsPathFullyQualified(mp4) && Path.GetFileName(mp4) == mp4)
            {
                string? mp3Folder = Path.GetDirectoryName(Path.GetFullPath(mp3));
                if (!string.IsNullOrEmpty(mp3Folder))
                {
                    mp4 = Path.Combine(mp3Folder, mp4);
                    txtMP4File.Text = mp4;
                }
            }

            var (audioInputPrefix, audioCodec, audioFilter) = GetAudioOptions(mp3, IsMkv(mp4));

            // Re-encoded audio: -shortest lets the video run ~2 s past the end of the audio
            // (encoder buffering), so end the output at the audio's length. Copied audio is exact.
            if (audioCodec != "-c:a copy")
            {
                TimeSpan outputLength = GetOutputLength(GetMp3Duration(mp3));
                if (outputLength > TimeSpan.Zero)
                    audioFilter = $"{audioFilter} -t {outputLength.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}".Trim();
            }

            // --- Mode-specific validation and arg building ---
            bool high = HighQuality;
            string ffmpegArgs, logInfo;
            List<double>? segmentEnds = null;  // Multiple mode: end time (s) of each grid row, for the progress highlight
            string[]? videoTextLines = null;   // Text mode: written to temp files just before FFmpeg runs

            // (MKV gets its lyrics from FFmpeg, see AddLyricsMetadataArg; MP4 is tagged after the conversion)
            bool lyricsViaFFmpeg = chkLyrics.Checked && IsMkv(mp4);

            if (!multiMode)
            {
                string image = cboImageFile.Text.Trim();
                if (radBlack.Checked)
                {
                    ffmpegArgs = BuildBlackBackgroundArgs(mp3, mp4, audioInputPrefix, audioCodec, audioFilter, high);
                    logInfo = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP3   : {mp3}\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Image : (black background, {(high ? $"{HighVideoWidth}x{HighVideoHeight}" : $"{VideoWidth}x{VideoHeight}")})\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP4   : {mp4}\n";
                }
                else if (radText.Checked)
                {
                    string[] lines = GetVideoTextLines();
                    if (lines.Length == 0)
                    {
                        MessageBox.Show("Please enter the text to show in the video.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txtVideoText.Focus();
                        return;
                    }
                    videoTextLines = lines;
                    ffmpegArgs = BuildBlackBackgroundArgs(mp3, mp4, audioInputPrefix, audioCodec, audioFilter, high,
                                                          BuildDrawTextFilter(lines, high));
                    logInfo = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP3   : {mp3}\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Text  : {string.Join(" / ", lines)}\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP4   : {mp4}\n";
                }
                else
                {
                    if (string.IsNullOrEmpty(image) || !File.Exists(image))
                    {
                        MessageBox.Show("Please select a valid image or video file.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    bool singleIsVideo = IsVideoFile(image);
                    ffmpegArgs = singleIsVideo
                        ? BuildSingleVideoArgs(image, mp3, mp4, audioInputPrefix, audioCodec, audioFilter, high)
                        : BuildSingleImageArgs(image, mp3, mp4, audioInputPrefix, audioCodec, audioFilter, high);
                    string singleLabel = singleIsVideo ? "Video" : "Image";
                    logInfo = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP3   : {mp3}\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {singleLabel,-5} : {image}\n" +
                              $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP4   : {mp4}\n";
                }
            }
            else
            {
                TimeSpan mp3Duration = GetMp3Duration(mp3);
                if (!TryBuildSegments(GetOutputLength(mp3Duration), out var segments, out string segError))
                {
                    MessageBox.Show(segError, AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                var effects = GetEffects();
                string[] transitions = ResolveTransitions(effects, segments.Count - 1);
                ffmpegArgs = BuildMultiImageArgs(mp3, mp4, segments, audioInputPrefix, audioCodec, audioFilter, high, effects, transitions);
                double endSeconds = 0;
                segmentEnds = segments.Select(sg => endSeconds += sg.Duration.TotalSeconds).ToList();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP3   : {mp3}");
                for (int i = 0; i < segments.Count; i++)
                {
                    string kind = IsVideoFile(segments[i].FilePath) ? "Video" : "Image";
                    sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind} {i + 1}: {segments[i].FilePath} ({FormatTime(segments[i].Duration)})");
                }
                if (transitions.Any(t => t != ""))
                {
                    string len = effects.TransitionSeconds.ToString("0.0", CultureInfo.InvariantCulture);
                    sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Transitions ({len} s): " +
                        (effects.Transition == "random"
                            ? string.Join(" / ", transitions.Select(TransitionLabel))
                            : TransitionLabel(effects.Transition)));
                }
                if (effects.SlowZoom)
                    sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Effects: Slow Zoom In");
                sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] MP4   : {mp4}");
                logInfo = sb.ToString();
            }

            if (GetSilenceSeconds() > 0)
                logInfo += $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Silence: {GetSilenceSeconds().ToString("0.###", CultureInfo.InvariantCulture)} s added at the end\n";

            if (lyricsViaFFmpeg)
            {
                string withLyrics = AddLyricsMetadataArg(ffmpegArgs, mp3);
                if (withLyrics.Length > MaxFFmpegArgsLength)
                {
                    // Windows would refuse to start FFmpeg ("The filename or extension is too long")
                    var answer = MessageBox.Show(
                        "The lyrics are too long to be included in an MKV file: the command that starts FFmpeg " +
                        "would be longer than Windows allows.\n\n" +
                        "Do you want to convert without the lyrics?\n" +
                        "(The lyrics can be included if you save the video as MP4.)",
                        AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                    if (answer != DialogResult.Yes) return;
                }
                else
                    ffmpegArgs = withLyrics;
            }

            if (!EnsureOutputFolderExists(mp4)) return;

            // --- Overwrite check ---
            if (File.Exists(mp4))
            {
                var answer = MessageBox.Show(
                    $"The output file already exists:\n{mp4}\n\nDo you want to overwrite it?",
                    AppTitle,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);

                if (answer != DialogResult.Yes)
                {
                    txtMP4File.Focus();
                    txtMP4File.SelectAll();
                    return;
                }
            }

            string? ffmpeg = FindFFmpeg();
            if (ffmpeg == null)
            {
                MessageBox.Show(
                    "FFmpeg not found. Place ffmpeg.exe next to this application or add it to PATH.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            btnConvert.Enabled = false;
            btnClear.Enabled = false;
            btnCancel.Enabled = true;
            btnOpenFile.Enabled = false;
            btnOpenLogFile.Enabled = false;
            _cancelRequested = false;
            _segmentEnds = segmentEnds;
            if (segmentEnds != null) tabImage.Enabled = false;   // the grid follows the progress, so lock it
            progressBar.Value = 0;
            lblEstimatedRemaining.Text = "Estimated remaining time: —";

            _lastLogFile = LogFiles.NewConversionLogFile();
            btnOpenLogFile.Enabled = true;

            // For the progress bar: the length of the video, trim and silence included
            TimeSpan mp3Length = GetMp3Duration(mp3);
            TimeSpan totalDuration = GetOutputLength(mp3Length);
            if (totalDuration <= TimeSpan.Zero) totalDuration = mp3Length;
            string? textWorkDir = null;

            try
            {
                // FFmpeg runs inside this folder so the text filter can use bare file names
                if (videoTextLines != null)
                    textWorkDir = WriteVideoTextFiles(videoTextLines);

                await RunFFmpegAsync(ffmpeg, ffmpegArgs, totalDuration, mp4, _lastLogFile, logInfo, textWorkDir);

                if (chkLyrics.Checked && !IsMkv(mp4))
                    WriteLyricsToMp4(mp3, mp4);

                btnOpenFile.Enabled = File.Exists(mp4);
                progressBar.Value = progressBar.Maximum;
                lblEstimatedRemaining.Text = "Estimated remaining time: Done";
                NotifyConversionFinished(mp4);
            }
            catch (OperationCanceledException)
            {
                btnOpenFile.Enabled = false;
                progressBar.Value = 0;
                lblEstimatedRemaining.Text = "Estimated remaining time: —";
            }
            catch (Exception ex)
            {
                btnOpenFile.Enabled = false;
                MessageBox.Show("Conversion failed: " + ex.Message, AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (_segmentEnds != null)
                {
                    _segmentEnds = null;
                    tabImage.Enabled = true;
                    SelectGridRow(0);
                }
                btnConvert.Enabled = true;
                btnClear.Enabled = true;
                btnCancel.Enabled = false;
                _ffmpegProcess = null;
                if (textWorkDir != null)
                    try { Directory.Delete(textWorkDir, recursive: true); } catch { }
            }
        }

        /// <summary>
        /// Returns an error message if <paramref name="path"/> contains a character that isn't
        /// allowed in a file or folder name on this OS (on Windows " &lt; &gt; | : * ? and control
        /// characters), otherwise null. FFmpeg only reports a cryptic exit code (-22) for those.
        /// (Same routine in all the SweWolf FFmpeg apps.)
        /// </summary>
        private static string? GetInvalidPathCharError(string path)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            string root = Path.GetPathRoot(path) ?? "";
            foreach (string name in path[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                int i = name.IndexOfAny(invalid);
                if (i < 0) continue;

                string found = char.IsControl(name[i]) ? "an invisible control character" : $"the character \"{name[i]}\"";
                string shown = string.Join(" ", invalid.Where(c => !char.IsControl(c)
                    && c != Path.DirectorySeparatorChar && c != Path.AltDirectorySeparatorChar));
                return $"\"{name}\" contains {found}, which is not allowed in file and folder names."
                    + (shown.Length > 0 ? $"\n\nThese characters are not allowed: {shown}" : "");
            }
            return null;
        }

        /// <summary>
        /// FFmpeg can't create folders, so offer to create a missing output folder
        /// (same routine as in SplitMediaFiles). False = cancelled or failed.
        /// </summary>
        private static bool EnsureOutputFolderExists(string outputPath)
        {
            string? folder = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (string.IsNullOrEmpty(folder) || Directory.Exists(folder)) return true;

            var answer = MessageBox.Show(
                $"The folder \"{folder}\" does not exist.\n\nDo you want to create it now?",
                AppTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question);

            if (answer != DialogResult.OK) return false;

            try
            {
                Directory.CreateDirectory(folder); // creates any missing intermediate subfolders too
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not create the folder:\n{folder}\n\n{ex.Message}",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private async void UpdateMp3Length()
        {
            string mp3 = txtMP3File.Text.Trim();
            if (string.IsNullOrEmpty(mp3) || !File.Exists(mp3))
            {
                lblLength.Text = "";
                _mp3Length = TimeSpan.Zero;
                ScheduleRecalculateDurations();
                return;
            }

            TimeSpan duration = await Task.Run(() => GetMp3Duration(mp3));

            // Discard result if the path changed while we were reading
            if (txtMP3File.Text.Trim() != mp3) return;

            lblLength.Text = duration > TimeSpan.Zero ? $"Length: {FormatLengthDisplay(duration)}" : "";
            _mp3Length = duration;
            ScheduleRecalculateDurations();
        }

        /// <summary>
        /// The length of the audio that actually ends up in the MP4: the whole MP3, or just the
        /// Start at/End at range when "Trim to a Range" is checked.
        /// </summary>
        private TimeSpan GetEffectiveAudioLength(TimeSpan mp3Length)
        {
            if (!chkTrimToRange.Checked) return mp3Length;

            TimeSpan start = TryParseRangeValue(txtInputStart.Text, mp3Length, out var s) ? s : TimeSpan.Zero;
            TimeSpan end = TryParseRangeValue(txtInputEnd.Text, mp3Length, out var e) && e < mp3Length ? e : mp3Length;
            return end > start ? end - start : TimeSpan.Zero;
        }

        private static string FormatLengthDisplay(TimeSpan t)
        {
            int totalSeconds = (int)Math.Round(t.TotalSeconds, MidpointRounding.AwayFromZero);
            int hours = totalSeconds / 3600;
            int minutes = totalSeconds % 3600 / 60;
            int seconds = totalSeconds % 60;
            if (hours >= 1) return $"{hours}:{minutes:D2}:{seconds:D2}";
            if (minutes >= 1) return $"{minutes}:{seconds:D2}";
            return $"{seconds} s";
        }

        private static TimeSpan GetMp3Duration(string mp3)
        {
            try
            {
                using var f = TagLib.File.Create(mp3);
                return f.Properties.Duration;
            }
            catch { return TimeSpan.Zero; }
        }

        // Video Quality (main window). Standard keeps the video small and fast. High: 1440p and up
        // gets better treatment from YouTube (as far as is known, VP9 and a higher bitrate for
        // every quality level, so Auto doesn't fall back to a blurry 360p/480p version of a
        // 720p upload). The frame is 2560x1440, or 1440x2560 when the first picture or video is
        // portrait (taller than wide), so 9:16 material fills the frame. Anything with another
        // shape gets black bars instead of being stretched.
        private bool HighQuality => cboVideoQuality.SelectedIndex == 1;

        private const int HighVideoWidth = 2560;
        private const int HighVideoHeight = 1440;
        private const string HighEncoderOptions = "-preset slow -crf 18";

        /// <summary>High frame size for a first file: portrait (1440x2560) or landscape (2560x1440).</summary>
        private static (int W, int H) HighFrameSize(string firstFile)
        {
            var (w, h) = GetImagePixelSize(firstFile);
            return h > w ? (HighVideoHeight, HighVideoWidth) : (HighVideoWidth, HighVideoHeight);
        }

        private static string HighScaleFilter(int w, int h) =>
            $"scale={w}:{h}:force_original_aspect_ratio=decrease:flags=lanczos," +
            $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1";

        private static string HighScaleFilterFor(string firstFile)
        {
            var (w, h) = HighFrameSize(firstFile);
            return HighScaleFilter(w, h);
        }

        private static string BuildSingleImageArgs(string image, string mp3, string mp4,
            string audioInputPrefix, string audioCodec, string audioFilter, bool high)
        {
            var parts = new List<string>
            {
                "-y", "-loop 1",
                $"-i \"{FfmpegPath(image)}\"",
                $"{audioInputPrefix}-i \"{FfmpegPath(mp3)}\"",
                "-c:v libx264", "-tune stillimage",
                high ? $"{HighEncoderOptions} -vf \"{HighScaleFilterFor(image)}\"" : "-vf \"scale=1280:-2\"",
                "-r 30", "-pix_fmt yuv420p",
                audioCodec,
            };
            if (!string.IsNullOrEmpty(audioFilter)) parts.Add(audioFilter);
            parts.AddRange(["-shortest", FastStartOption(mp4), $"\"{FfmpegPath(mp4)}\""]);
            return string.Join(" ", parts);
        }

        // Size of the generated video for Black Screen and Text (16:9)
        private const int VideoWidth = 1280;
        private const int VideoHeight = 720;

        /// <summary>
        /// Black Screen and Text modes: FFmpeg generates a solid black 16:9 video itself.
        /// <paramref name="videoFilter"/> draws on top of it (the text).
        /// </summary>
        private static string BuildBlackBackgroundArgs(string mp3, string mp4,
            string audioInputPrefix, string audioCodec, string audioFilter, bool high, string? videoFilter = null)
        {
            var parts = new List<string>
            {
                "-y",
                high
                    ? $"-f lavfi -i \"color=c=black:s={HighVideoWidth}x{HighVideoHeight}:r=30\""
                    : $"-f lavfi -i \"color=c=black:s={VideoWidth}x{VideoHeight}:r=30\"",
                // Full paths: in Text mode FFmpeg runs in a temp folder
                $"{audioInputPrefix}-i \"{FfmpegPath(Path.GetFullPath(mp3))}\"",
            };
            if (!string.IsNullOrEmpty(videoFilter)) parts.Add($"-vf \"{videoFilter}\"");
            parts.AddRange(
            [
                "-map 0:v", "-map 1:a",
                "-c:v libx264", "-tune stillimage", high ? HighEncoderOptions : "", "-pix_fmt yuv420p",
                audioCodec,
            ]);
            if (!string.IsNullOrEmpty(audioFilter)) parts.Add(audioFilter);
            parts.AddRange(["-shortest", FastStartOption(mp4), $"\"{FfmpegPath(Path.GetFullPath(mp4))}\""]);
            return string.Join(" ", parts);
        }

        private static string BuildSingleVideoArgs(string video, string mp3, string mp4,
            string audioInputPrefix, string audioCodec, string audioFilter, bool high)
        {
            var parts = new List<string>
            {
                "-y",
                // -stream_loop re-reads the clip from the file. (The loop filter kept every frame
                // in RAM, e.g. 2.6 GB for a 60 s 720p clip, and cut clips over 32767 frames.)
                $"-stream_loop -1 -i \"{FfmpegPath(video)}\"",
                $"{audioInputPrefix}-i \"{FfmpegPath(mp3)}\"",
                "-map 0:v", "-map 1:a",
                "-c:v libx264", high ? $"{HighEncoderOptions} -vf \"{HighScaleFilterFor(video)}\"" : "", "-r 30", "-pix_fmt yuv420p",
                audioCodec,
            };
            if (!string.IsNullOrEmpty(audioFilter)) parts.Add(audioFilter);
            parts.AddRange(["-shortest", FastStartOption(mp4), $"\"{FfmpegPath(mp4)}\""]);
            return string.Join(" ", parts);
        }

        /// <summary>
        /// Runs FFprobe and returns the first line it prints, or "" if it fails.
        /// </summary>
        private static string RunFfprobe(string arguments)
        {
            try
            {
                // Derive ffprobe path from same folder as ffmpeg, else rely on PATH
                string ffprobe = "ffprobe";
                string? ffmpeg = FindFFmpeg();
                if (ffmpeg != null)
                {
                    string candidate = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
                    if (File.Exists(candidate)) ffprobe = candidate;
                }

                var psi = new System.Diagnostics.ProcessStartInfo(ffprobe, arguments)
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return "";
                string line = proc.StandardOutput.ReadLine() ?? "";
                proc.WaitForExit();
                return line.Trim();
            }
            catch { return ""; }
        }

        private static (int W, int H) GetImagePixelSize(string path)
        {
            if (IsVideoFile(path))
            {
                string line = RunFfprobe($"-v error -select_streams v:0 -show_entries stream=width,height -of csv=s=x:p=0 \"{FfmpegPath(path)}\"");
                var parts = line.Split('x');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out int w) &&
                    int.TryParse(parts[1], out int h))
                {
                    // FFmpeg turns a clip with a 90/270 degree rotation flag (phone videos) upright,
                    // so the picture it works with has width and height swapped.
                    string rot = RunFfprobe($"-v error -select_streams v:0 -show_entries stream_side_data=rotation -of csv=p=0 \"{FfmpegPath(path)}\"");
                    if (double.TryParse(rot, NumberStyles.Float, CultureInfo.InvariantCulture, out double deg) &&
                        Math.Abs(Math.Abs(deg) % 180 - 90) < 1)
                        return (h, w);
                    return (w, h);
                }
                return (1280, 720);
            }

            try
            {
                using var img = System.Drawing.Image.FromFile(path);
                return (img.Width, img.Height);
            }
            catch
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(path);
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    return (bmp.PixelWidth, bmp.PixelHeight);
                }
                catch { return (1280, 720); }
            }
        }

        // Slow Zoom In: how far an image zooms in (0.10 = 10%) and the frame rate zoompan renders at
        private const double SlowZoomAmount = 0.10;
        private const int ZoomFrameRate = 30;

        private static string BuildMultiImageArgs(string mp3, string mp4, List<ImageSegment> segments,
            string audioInputPrefix, string audioCodec, string audioFilter, bool high, ImageEffects fx,
            string[] transitions)
        {
            // Standard: target size from the first image, both dimensions even (libx264 requirement).
            // High: 2560x1440, or 1440x2560 when the first file is portrait.
            string sf;
            int outW, outH;
            if (high)
            {
                (outW, outH) = HighFrameSize(segments[0].FilePath);
                sf = HighScaleFilter(outW, outH);
            }
            else
            {
                var (tw, th) = GetImagePixelSize(segments[0].FilePath);
                tw = (tw / 2) * 2;
                th = (th / 2) * 2;
                sf = $"scale={tw}:{th}:force_original_aspect_ratio=decrease," +
                     $"pad={tw}:{th}:(ow-iw)/2:(oh-ih)/2,setsar=1";
                (outW, outH) = (tw, th);
            }

            var sb = new System.Text.StringBuilder("-y ");

            string Secs(double s) => s.ToString("F3", CultureInfo.InvariantCulture);
            string Num(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

            // Transitions (xfade): transitions[k - 1] is the xfade name for the switch into
            // segment k, or "" for a plain cut. The two pictures overlap while it runs, so it is
            // centered on the Start Time of segment k: half of it (half[k]) before that time and
            // half after. Segment i's stream is therefore half[i] longer at the start and
            // half[i + 1] longer at the end than its slot, and every picture still appears at its
            // Start Time. A transition is cut short when a neighboring segment is shorter than it.
            int n = segments.Count;
            double[] dur = segments.Select(s => s.Duration.TotalSeconds).ToArray();
            double[] half = new double[n + 1];
            for (int k = 1; k < n; k++)
            {
                if (string.IsNullOrEmpty(transitions[k - 1])) continue;
                double h = Math.Min(fx.TransitionSeconds / 2, Math.Min(dur[k - 1], dur[k]) / 2);
                if (h >= 0.02) half[k] = h;   // anything shorter is not visible: a cut
            }
            bool anyTransition = half.Any(h => h > 0);
            double Ext(int i) => dur[i] + half[i] + half[i + 1];

            for (int i = 0; i < n; i++)
            {
                var seg = segments[i];
                // A video repeats (-stream_loop, re-read from the file) until the segment's
                // duration (-t). A picture is read once and repeated in the filter graph below:
                // an endless "-loop 1" picture input made FFmpeg 9 hang (no frames, no output)
                // when it was mixed with other segments in the concat filter.
                // The input is cut 20 ms short of the segment: a video whose length equals the
                // slot (rounded up to 1 ms) would otherwise let the first frame of the next
                // loop through for one frame. The filter graph below holds the last frame for
                // those 20 ms instead.
                if (IsVideoFile(seg.FilePath))
                {
                    double inputSecs = Math.Max(0.001, Ext(i) - 0.02);
                    sb.Append($"-stream_loop -1 -t {Secs(inputSecs)} -i \"{FfmpegPath(seg.FilePath)}\" ");
                }
                else
                    sb.Append($"-i \"{FfmpegPath(seg.FilePath)}\" ");
            }

            sb.Append($"{audioInputPrefix}-i \"{FfmpegPath(mp3)}\" ");

            sb.Append("-filter_complex \"");
            var graph = new List<string>();

            for (int i = 0; i < n; i++)
            {
                double secs = Ext(i);
                string hold;
                if (IsVideoFile(segments[i].FilePath))
                    hold = $",tpad=stop_mode=clone:stop_duration=1,trim=duration={Secs(secs)},setpts=PTS-STARTPTS";
                else if (fx.SlowZoom)
                {
                    // Slow Zoom In: zoompan makes one output frame per step from the single
                    // picture frame, zooming from 100% to 100% + SlowZoomAmount around the centre.
                    // The picture is scaled up 2x first: zoompan rounds the crop to whole pixels,
                    // which would make the movement jerky at the normal size.
                    int frames = Math.Max(2, (int)Math.Ceiling(secs * ZoomFrameRate) + 1);
                    hold = $",scale=iw*2:ih*2:flags=bicubic," +
                           $"zoompan=z='1+{Num(SlowZoomAmount)}*on/{frames}':x='(iw-iw/zoom)/2':y='(ih-ih/zoom)/2'" +
                           $":d={frames}:s={outW}x{outH}:fps={ZoomFrameRate}," +
                           $"setsar=1,trim=duration={Secs(secs)},setpts=PTS-STARTPTS";
                }
                else
                    hold = $",loop=loop=-1:size=1,trim=duration={Secs(secs)},setpts=PTS-STARTPTS";

                // xfade needs both inputs to have the same frame rate, time base and pixel format
                if (anyTransition)
                    hold += $",fps={ZoomFrameRate},format=yuv420p";

                graph.Add($"[{i}:v]{sf}{hold}[v{i}]");
            }

            if (!anyTransition)
            {
                graph.Add(string.Concat(Enumerable.Range(0, n).Select(i => $"[v{i}]")) + $"concat=n={n}:v=1:a=0[v]");
            }
            else
            {
                // One step per switch: xfade for a transition, concat for a cut. The result of a
                // step starts at 0, so an xfade starts at (Start Time of the next segment - half).
                string cur = "v0";
                double boundary = dur[0];
                for (int k = 1; k < n; k++)
                {
                    string next = k == n - 1 ? "v" : $"x{k}";
                    graph.Add(half[k] > 0
                        ? $"[{cur}][v{k}]xfade=transition={transitions[k - 1]}:duration={Num(2 * half[k])}:offset={Num(boundary - half[k])}[{next}]"
                        // (concat leaves a microsecond time base that a later xfade rejects)
                        : $"[{cur}][v{k}]concat=n=2:v=1:a=0,fps={ZoomFrameRate}[{next}]");
                    cur = next;
                    boundary += dur[k];
                }
            }
            sb.Append(string.Join(";", graph)).Append("\" ");

            sb.Append($"-map \"[v]\" -map \"{n}:a\" ");
            // The stillimage tune suits a picture that doesn't move, not a zoom
            string tune = fx.SlowZoom ? "" : "-tune stillimage ";
            sb.Append($"-c:v libx264 {tune}{(high ? HighEncoderOptions + " " : "")}-r 30 -pix_fmt yuv420p {audioCodec} ");
            if (!string.IsNullOrEmpty(audioFilter)) sb.Append($"{audioFilter} ");
            sb.Append($"-shortest {FastStartOption(mp4)} ");
            sb.Append($"\"{mp4}\"");

            return sb.ToString();
        }

        /// <summary>
        /// Each file lasts until the next row's start (see <see cref="TryResolveStarts"/>), and the
        /// last one until the end of the audio. The files together therefore always cover exactly
        /// <paramref name="audioLength"/>, so -shortest never cuts the audio.
        /// </summary>
        private bool TryBuildSegments(TimeSpan audioLength, out List<ImageSegment> segments, out string error)
        {
            segments = [];
            error = "";

            var dataRows = GetGridDataRows();

            if (dataRows.Count == 0)
            {
                error = "Add at least one image or video to the Multiple Images/Videos list.";
                return false;
            }

            if (audioLength <= TimeSpan.Zero)
            {
                error = "Could not determine the length of the audio. Check the MP3 file and the Start at/End at values.";
                return false;
            }

            for (int i = 0; i < dataRows.Count; i++)
            {
                string? file = dataRows[i].Cells[colFile.Index].Value?.ToString()?.Trim();
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    error = $"Row {i + 1}: file not found:\n{file}";
                    return false;
                }
            }

            // Blank Start Times are filled in here
            if (!TryReadRows(dataRows, out var rows, out error)
                || !TryResolveStarts(rows, audioLength, out var starts, out error))
                return false;

            for (int i = 0; i < dataRows.Count; i++)
            {
                // Rows that would start after the end of the audio are left out
                if (starts[i] >= audioLength) break;
                TimeSpan end = i < dataRows.Count - 1 && starts[i + 1] < audioLength ? starts[i + 1] : audioLength;
                string file = dataRows[i].Cells[colFile.Index].Value!.ToString()!.Trim();
                segments.Add(new ImageSegment(file, end - starts[i]));
            }

            return true;
        }

        // How much video must be encoded before Open File is enabled for an MKV that is still being created
        // (Matroska writes in clusters of up to 5 s, so a smaller value could open an empty file)
        private const double PlayWhileConvertingSeconds = 10;

        // ... and the estimated remaining conversion time must be at most this share of the video length
        private const double PlayWhileConvertingMargin = 0.8;

        private Task RunFFmpegAsync(string ffmpeg, string ffmpegArgs, TimeSpan totalDuration,
                                     string mp4, string logFile, string logInfo, string? workingDir = null)
        {
            return Task.Run(() =>
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = ffmpegArgs,
                    WorkingDirectory = workingDir ?? "",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = psi };
                _ffmpegProcess = process;

                var startTime = DateTime.UtcNow;
                bool isMkv = IsMkv(mp4);

                LogFiles.AppendFFmpegCall(ffmpeg, ffmpegArgs);
                process.Start();

                using var log = new StreamWriter(logFile, append: false, System.Text.Encoding.UTF8);
                log.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] FFmpeg: {ffmpeg}");
                log.Write(logInfo);
                log.WriteLine();

                string? line;
                while ((line = process.StandardError.ReadLine()) != null)
                {
                    log.WriteLine(line);
                    // Track encoding position via "time=HH:MM:SS.ms"
                    var tm = Regex.Match(line, @"time=(\d+):(\d+):(\d+\.\d+)");
                    if (tm.Success && totalDuration > TimeSpan.Zero)
                    {
                        double current = int.Parse(tm.Groups[1].Value) * 3600
                                       + int.Parse(tm.Groups[2].Value) * 60
                                       + double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                        double percent = Math.Min(current / totalDuration.TotalSeconds, 1.0);
                        int progressValue = (int)(percent * 100);

                        string remaining = "—";
                        bool encodingFastEnough = false;
                        if (percent > 0.01)
                        {
                            var elapsed = DateTime.UtcNow - startTime;
                            var left = TimeSpan.FromSeconds(elapsed.TotalSeconds / percent) - elapsed;
                            remaining = left.TotalSeconds < 60
                                ? $"{(int)left.TotalSeconds}s"
                                : $"{(int)left.TotalMinutes}m {left.Seconds}s";
                            // A player started now needs the full video length to reach the end, so it never
                            // catches up with FFmpeg if the conversion finishes sooner than that (with a margin,
                            // because the speed varies from image to image)
                            encodingFastEnough = left.TotalSeconds <= totalDuration.TotalSeconds * PlayWhileConvertingMargin;
                        }

                        Invoke(() =>
                        {
                            // MKV can be played while it is being written. Open File is enabled once ~10 s of video
                            // exist AND the conversion is expected to stay ahead of the player (no seeking ahead)
                            if (isMkv && !btnOpenFile.Enabled && encodingFastEnough
                                && current >= PlayWhileConvertingSeconds && File.Exists(mp4))
                                btnOpenFile.Enabled = true;
                            progressBar.Value = progressValue;
                            if (_segmentEnds != null)
                            {
                                int row = _segmentEnds.FindIndex(end => current < end);
                                SelectGridRow(row < 0 ? _segmentEnds.Count - 1 : row);
                            }
                            lblEstimatedRemaining.Text = $"Estimated remaining time: {remaining}";
                        });
                    }
                }

                process.WaitForExit();

                if (_cancelRequested)
                {
                    try { if (File.Exists(mp4)) File.Delete(mp4); } catch { }
                    throw new OperationCanceledException();
                }

                if (process.ExitCode != 0)
                    throw new Exception($"FFmpeg exited with code {process.ExitCode}.");
            });
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // The start-up size is the smallest the layout looks right at. Taken here, after
            // DPI/font scaling, so it holds at any display scale.
            MinimumSize = Size;

            // Deletes old conversion logs in the background
            LogFiles.DeleteOldLogsOncePerDay();

            // Check for updates in the background, does not block startup
            if (AppSettings.CheckForUpdatesOnStartup == "Yes")
                _ = CheckForUpdatesAsync();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // A project file given as the start argument. Opened here, not in the constructor,
            // so its messages (e.g. files that were not found) appear on top of the window.
            if (_startupProject != null)
            {
                string path = _startupProject;
                _startupProject = null;
                LoadProjectFile(path);
            }
            // Started without a file: after a crash, offer the draft that was in use. Not when a
            // file was given: the user is then starting on something else.
            else if (StyleManager.StartArguments.Length <= 1)
                AskToRestoreCrashedDraft();
        }

        /// <summary>
        /// Plays a sound, shows a message box, or does nothing, as chosen in Settings.
        /// </summary>
        private void NotifyConversionFinished(string mp4)
        {
            switch (AppSettings.ActionWhenConversionFinished)
            {
                case "Play a Sound":
                    SoundLibrary.Play(AppSettings.FinishedConversionSoundFile);
                    break;
                case "None":
                    break;
                default: // "Message Box"
                    MessageBox.Show(
                        "Conversion completed successfully!\n\nOutput file:\n" + mp4,
                        AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    break;
            }
        }

        private async Task CheckForUpdatesAsync()
        {
            var currentVersion = System.Reflection.Assembly
                .GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

            var result = await GitHubUpdateChecker.CheckAsync(
                "SweWolf", "MP3toMP4", currentVersion);

            if (result is { IsUpdateAvailable: true } && !IsDisposed)
            {
                _updateReleasePageUrl = result.ReleasePageUrl;
                menuNewVersion.Visible = true;
            }
        }

        /// <summary>
        /// The colors the app sets itself (the standard controls follow the style by themselves):
        /// the "new version" menu item is green, a lighter green on dark (amber in Custom when the text color is green too); the progress bar paints itself.
        /// </summary>
        private void ApplyStyleColors()
        {
            bool dark = StyleManager.IsDark;
            // Custom with a greenish text color: amber instead, so the item still stands out
            float hue = StyleManager.TextColor.GetHue();
            menuNewVersion.ForeColor = StyleManager.IsCustom && hue is >= 70f and <= 170f ? Color.FromArgb(255, 190, 60)
                                     : dark ? Color.FromArgb(110, 215, 155) : Color.Green;
            progressBar.Invalidate();

            // The tab control paints itself (StyledTabControl); the pages get one color of our own in both styles
            Color pageColor = dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(250, 250, 250);
            tabImage.PageColor = pageColor;
            foreach (TabPage page in new[] { tabSingle, tabMultiple })
            {
                page.UseVisualStyleBackColor = false;
                page.BackColor = pageColor;
            }
            tabImage.Invalidate();

            // The default link colors are dark blue: unreadable on dark
            lnkVideoFile.LinkColor = StyleManager.IsCustom ? StyleManager.TextColor
                : dark ? Color.FromArgb(110, 170, 255) : Color.FromArgb(0, 0, 255);
            lnkVideoFile.ActiveLinkColor = dark ? Color.FromArgb(160, 200, 255) : Color.FromArgb(255, 0, 0);
            lnkVideoFile.VisitedLinkColor = lnkVideoFile.LinkColor;

            // The grid: its headers and background come from the visual style (light), so dark colors are set by hand
            grdFiles.EnableHeadersVisualStyles = !dark;
            grdFiles.BackgroundColor = dark ? Color.FromArgb(45, 45, 45) : SystemColors.AppWorkspace;
            grdFiles.GridColor = StyleManager.IsCustom ? StyleManager.BorderColor : dark ? Color.FromArgb(80, 80, 80) : SystemColors.ControlDark;
            var header = grdFiles.ColumnHeadersDefaultCellStyle;
            header.BackColor = dark ? Color.FromArgb(55, 55, 55) : Color.Empty;
            header.ForeColor = dark ? StyleManager.TextColor : Color.Empty;
            header.SelectionBackColor = header.BackColor;
            header.SelectionForeColor = header.ForeColor;
            var rowHeader = grdFiles.RowHeadersDefaultCellStyle;
            rowHeader.BackColor = header.BackColor;
            rowHeader.ForeColor = header.ForeColor;
            rowHeader.SelectionBackColor = header.BackColor;
            rowHeader.SelectionForeColor = header.ForeColor;
            grdFiles.DefaultCellStyle.BackColor = dark ? Color.FromArgb(32, 32, 32) : Color.Empty;
            grdFiles.DefaultCellStyle.ForeColor = dark ? StyleManager.TextColor : Color.Empty;
            colDuration.DefaultCellStyle.ForeColor = StyleManager.DimTextColor;
        }

        private void menuNewVersion_Click(object? sender, EventArgs e)
        {
            if (_updateReleasePageUrl != null)
                Process.Start(new ProcessStartInfo(_updateReleasePageUrl) { UseShellExecute = true });
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Button? button = keyData switch
            {
                Keys.Control | Keys.O => btnOpenFile,
                Keys.Control | Keys.Shift | Keys.O => btnOpenFolder,
                Keys.Control | Keys.E => btnConvert,
                Keys.Alt | Keys.B => btnBrowseForMp3File,
                _ => null
            };

            if (button != null)
            {
                if (button.Enabled) button.PerformClick();
                return true;
            }

            if (keyData == Keys.F6)
            {
                txtMP3File.Focus();
                txtMP3File.SelectAll();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // First the project: saved by itself with Autosave on, else "Do you want to save the changes?"
            if (!ConfirmLeaveProject())
            {
                e.Cancel = true;
                return;
            }

            if (_ffmpegProcess != null && !_ffmpegProcess.HasExited)
            {
                var result = MessageBox.Show(
                    "Conversion in progress. If you close the application, the output file will be deleted.",
                    AppTitle,
                    MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (result != DialogResult.OK)
                {
                    e.Cancel = true;
                    return;
                }

                _cancelRequested = true;
                try { _ffmpegProcess.Kill(entireProcessTree: true); } catch { }

                string mp4 = txtMP4File.Text.Trim();
                try { if (File.Exists(mp4)) File.Delete(mp4); } catch { }
            }

            // A restart opens the same work again: the project, or the draft of work that has no project
            // (the draft gets its latest changes first, EndDraftSession below leaves it behind)
            if (_restartRequested)
            {
                if (_projectPath == null && HasWork) UpdateDraft();
                _restartTarget = _projectPath ?? (HasWork ? _draftPath : null);
            }

            // A normal close: the draft gets the latest changes, and the next start has nothing to ask
            EndDraftSession();

            base.OnFormClosing(e);
        }

        private void btnCancel_Click(object? sender, EventArgs e)
        {
            var result = MessageBox.Show(
                "Are you sure you want to cancel the conversion?",
                AppTitle,
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (result != DialogResult.OK) return;

            _cancelRequested = true;
            try { _ffmpegProcess?.Kill(entireProcessTree: true); } catch { }
        }

        private void menuCreateShortcut_Click(object? sender, EventArgs e)
        {
            using var form = new CreateShortcutForm(Application.ExecutablePath);
            form.ShowDialog(this);
        }

        private void menuSettings_Click(object? sender, EventArgs e)
        {
            string styleBefore = AppSettings.AppStyle + "|" + AppSettings.CustomColor;
            using var form = new SettingsForm();
            form.ShowDialog(this);
            // The style is only used from the next start (windows that are open cannot be themed again): offer to restart now
            string styleAfter = AppSettings.AppStyle + "|" + AppSettings.CustomColor;
            bool styleChanged = AppSettings.AppStyle != styleBefore.Split('|')[0]
                                || (AppSettings.AppStyle == "Custom" && styleAfter != styleBefore);
            if (styleChanged && MessageBox.Show(this,
                    $"The new style is not used until {AppTitle} is restarted.\n\nDo you want to restart it now?",
                    AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                RestartApp();
            // Autosave Projects may have been changed
            menuAutosave.Checked = AutosaveOn;
            CheckProjectChanges();
        }

        private bool _restartRequested;
        private string? _restartTarget;

        /// <summary>
        /// Closes the window the normal way (so a project is saved or the questions about it are asked, and
        /// a running conversion is asked about) and then starts the program again with the same work:
        /// the open project, or the draft of the work that has no project. If the user cancels one of the
        /// questions, the window stays and nothing restarts.
        /// </summary>
        private void RestartApp()
        {
            _restartRequested = true;
            Close();
            _restartRequested = false;   // only reached when the window stayed open
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (!_restartRequested) return;
            try
            {
                var start = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false };
                if (_restartTarget != null) start.ArgumentList.Add(_restartTarget);
                Process.Start(start);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"{AppTitle} could not be restarted:\n{ex.Message}\n\nStart it yourself to use the new style.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void aboutToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            using var form = new AboutForm();
            form.ShowDialog(this);
        }

        private bool _gridUpdating;
        private bool _recalcPending;

        private List<DataGridViewRow> GetGridDataRows() =>
            grdFiles.Rows.Cast<DataGridViewRow>().Where(r => !r.IsNewRow).ToList();

        private string LastGridFile() =>
            GetGridDataRows().LastOrDefault()?.Cells[0].Value?.ToString() ?? "";

        private void GrdFiles_CellValidating(object? sender, DataGridViewCellValidatingEventArgs e)
        {
            if (e.ColumnIndex != colStart.Index && e.ColumnIndex != colDuration.Index) return;
            // Read-only cells show calculated text (e.g. "(to the end)"), not user input
            if (grdFiles.Rows[e.RowIndex].Cells[e.ColumnIndex].ReadOnly) return;
            string? val = e.FormattedValue?.ToString();
            if (string.IsNullOrWhiteSpace(val)) return;
            if (e.ColumnIndex == colDuration.Index && TryParseTime(val, out var typedDuration) && typedDuration <= TimeSpan.Zero)
            {
                e.Cancel = true;
                MessageBox.Show("The duration must be longer than zero.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!TryParseTime(val, out _))
            {
                e.Cancel = true;
                MessageBox.Show("The time is not valid. Enter it as H:MM:SS, M:SS, or plain seconds (e.g. 1:23:45, 2:07, 90, 7.5). " +
                                "'.' or ',' both work for the fraction.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Queues <see cref="RecalculateDurations"/> to run once the current grid event has
        /// finished. Row add/remove events fire in the middle of DataGridView's own processing,
        /// where changing cell values or ReadOnly flags isn't safe.
        /// </summary>
        private void ScheduleRecalculateDurations()
        {
            if (_recalcPending || !IsHandleCreated) return;
            _recalcPending = true;
            BeginInvoke(() =>
            {
                _recalcPending = false;
                RecalculateDurations();
            });
        }

        /// <summary>
        /// Refreshes the Duration column and locks the first row's Start Time at 0:00. A typed
        /// Duration is left alone. Otherwise a video shows its own full length (gray) and a
        /// picture shows the time up to the next typed Start Time, if there is one. Nothing is
        /// shared out here: blank Start Times are only filled in when converting.
        /// </summary>
        private void RecalculateDurations()
        {
            // Mid-edit: the value being typed isn't committed yet. CellEndEdit schedules another run.
            if (_gridUpdating || grdFiles.IsCurrentCellInEditMode) return;

            var dataRows = GetGridDataRows();

            _gridUpdating = true;
            try
            {
                for (int i = 0; i < dataRows.Count; i++)
                {
                    var startCell = dataRows[i].Cells[colStart.Index];
                    startCell.ReadOnly = i == 0;
                    if (i == 0 && startCell.Value?.ToString() != "0:00")
                        startCell.Value = "0:00";

                    // The last row lasts until the end of the audio, so its duration can't be typed
                    var durCell = dataRows[i].Cells[colDuration.Index];
                    bool last = i == dataRows.Count - 1;
                    durCell.ReadOnly = last;
                    if (last) durCell.Tag = null;

                    bool typed = IsTypedDuration(durCell);
                    durCell.Style.ForeColor = typed ? StyleManager.TextColor : Color.Empty;
                    if (typed) continue;

                    string duration = "";
                    string file = dataRows[i].Cells[colFile.Index].Value?.ToString()?.Trim() ?? "";
                    if (last)
                        duration = "(to the end)";
                    else if (IsVideoFile(file))
                    {
                        if (File.Exists(file) && GetVideoLength(file) is { } length)
                            duration = FormatTime(length);
                    }
                    else if (TryParseTime(startCell.Value?.ToString(), out var start)
                        && TryParseTime(dataRows[i + 1].Cells[colStart.Index].Value?.ToString(), out var next)
                        && next > start)
                        duration = FormatTime(next - start);

                    durCell.Value = duration;
                }
            }
            finally
            {
                _gridUpdating = false;
            }
        }

        /// <summary>
        /// Parses "7", "0:07", "0:00:07" and fractional/comma variants ("7.5", "7,5") as a duration.
        /// </summary>
        private static bool TryParseTime(string? input, out TimeSpan result)
        {
            result = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(input)) return false;

            string normalized = input.Trim().Replace(',', '.');
            var parts = normalized.Split(':');

            static bool TryNum(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

            // Plain seconds
            if (parts.Length == 1 && TryNum(parts[0], out double secOnly) && secOnly >= 0)
            {
                result = TimeSpan.FromSeconds(secOnly);
                return true;
            }

            // M:SS  — two parts means minutes:seconds, not hours:minutes
            if (parts.Length == 2 && TryNum(parts[0], out double min) && TryNum(parts[1], out double sec) && min >= 0 && sec >= 0)
            {
                result = TimeSpan.FromSeconds(min * 60 + sec);
                return true;
            }

            // H:MM:SS — three parts
            if (parts.Length == 3 && TryNum(parts[0], out double hr) && TryNum(parts[1], out double mn) && TryNum(parts[2], out double sc) &&
                hr >= 0 && mn >= 0 && sc >= 0)
            {
                result = TimeSpan.FromSeconds(hr * 3600 + mn * 60 + sc);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Same as <see cref="TryParseTime"/>, but also accepts a trailing "%" (e.g. "45%",
        /// "45.5 %") meaning that percentage of <paramref name="totalDuration"/>. Deliberately does
        /// NOT rewrite the textbox to the resolved time - the percentage is meant to stay reusable
        /// across different MP3 files of different lengths, re-evaluated fresh each time.
        /// </summary>
        private static bool TryParseRangeValue(string? input, TimeSpan totalDuration, out TimeSpan result)
        {
            result = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(input)) return false;

            string trimmed = input.Trim();
            if (trimmed.EndsWith('%'))
            {
                string normalized = trimmed[..^1].Trim().Replace(',', '.');
                if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) || percent < 0)
                    return false;

                result = TimeSpan.FromSeconds(totalDuration.TotalSeconds * percent / 100.0);
                return true;
            }

            return TryParseTime(trimmed, out result);
        }

        private static string FormatTime(TimeSpan t)
        {
            // Round (not truncate) to one decimal place, e.g. 7.25 → "0:07.3"
            t = TimeSpan.FromMilliseconds(Math.Round(t.TotalMilliseconds / 100, MidpointRounding.AwayFromZero) * 100);
            string frac = t.Milliseconds > 0
                ? $".{t.Milliseconds / 100}"
                : "";

            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}{frac}"
                : $"{t.Minutes}:{t.Seconds:D2}{frac}";
        }

        /// <summary>One list row as typed: blank Start Time / Duration are null.</summary>
        private record RowTimes(bool IsVideo, TimeSpan? Start, TimeSpan? Duration, TimeSpan? VideoLength);

        private readonly Dictionary<string, (DateTime Stamp, TimeSpan Length)> _videoLengths = [];

        /// <summary>The length of a video file (cached; null if it can't be read).</summary>
        private TimeSpan? GetVideoLength(string path)
        {
            try
            {
                var stamp = File.GetLastWriteTimeUtc(path);
                if (_videoLengths.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                    return cached.Length;
                string text = RunFfprobe($"-v error -show_entries format=duration -of csv=p=0 \"{FfmpegPath(path)}\"");
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec <= 0)
                    return null;
                var length = TimeSpan.FromSeconds(sec);
                _videoLengths[path] = (stamp, length);
                return length;
            }
            catch { return null; }
        }

        /// <summary>A Duration the user typed (as opposed to one shown by the program).</summary>
        private static bool IsTypedDuration(DataGridViewCell cell) => cell.Tag is "typed";

        private bool TryReadRows(List<DataGridViewRow> dataRows, out List<RowTimes> rows, out string error)
        {
            rows = [];
            error = "";
            for (int i = 0; i < dataRows.Count; i++)
            {
                string file = dataRows[i].Cells[colFile.Index].Value?.ToString()?.Trim() ?? "";
                bool isVideo = IsVideoFile(file);

                TimeSpan? start = null;
                string? startText = dataRows[i].Cells[colStart.Index].Value?.ToString();
                if (i == 0)
                    start = TimeSpan.Zero;
                else if (!string.IsNullOrWhiteSpace(startText))
                {
                    if (!TryParseTime(startText, out var t))
                    {
                        error = $"Row {i + 1}: invalid Start Time.";
                        return false;
                    }
                    start = t;
                }

                TimeSpan? duration = null;
                var durCell = dataRows[i].Cells[colDuration.Index];
                if (IsTypedDuration(durCell))
                {
                    if (!TryParseTime(durCell.Value?.ToString(), out var d) || d <= TimeSpan.Zero)
                    {
                        error = $"Row {i + 1}: invalid Duration.";
                        return false;
                    }
                    duration = d;
                }

                rows.Add(new RowTimes(isVideo, start, duration,
                    isVideo && File.Exists(file) ? GetVideoLength(file) : null));
            }
            return true;
        }

        /// <summary>
        /// Works out the start of every row when converting.
        /// A typed Start Time is used as it is. Without one, a row starts when the row before it
        /// ends: after its typed Duration, or after the full length of a video. A picture has no
        /// length of its own, so it needs a typed Duration (or a typed Start Time on the next row),
        /// except for the pictures at the very end of the list: they share the time that is left
        /// equally, in whole seconds (the last one gets what is left over). The last row always
        /// lasts until the end of the audio. A video that is shorter than its time slot is
        /// repeated, a longer one is cut.
        /// </summary>
        private static bool TryResolveStarts(List<RowTimes> rows, TimeSpan audioLength,
                                             out List<TimeSpan> starts, out string error)
        {
            starts = [];
            error = "";
            int n = rows.Count;
            if (n == 0) return true;

            // First row of the pictures at the end of the list that have no typed Duration
            int tail = n;
            while (tail > 0 && !rows[tail - 1].IsVideo && rows[tail - 1].Duration == null) tail--;

            var result = new TimeSpan[n];
            for (int i = 1; i <= Math.Min(tail, n - 1); i++)
            {
                if (rows[i].Start != null)
                {
                    result[i] = rows[i].Start!.Value;
                    continue;
                }
                var prev = rows[i - 1];
                TimeSpan? length = prev.Duration ?? prev.VideoLength;
                if (length == null)
                {
                    error = prev.IsVideo
                        ? $"Row {i}: the length of the video could not be read. Type a Duration for it."
                        : $"Row {i}: type a Duration for this picture, or a Start Time for row {i + 1}.";
                    return false;
                }
                result[i] = result[i - 1] + length.Value;
            }

            // The pictures at the end share the time up to the next typed Start Time or the end
            if (tail < n)
            {
                if (result[tail] >= audioLength)
                {
                    for (int i = tail + 1; i < n; i++) result[i] = audioLength;
                }
                else
                {
                    int anchor = tail;
                    while (true)
                    {
                        int next = anchor + 1;
                        while (next < n && rows[next].Start == null) next++;
                        int blanks = next - anchor - 1;
                        TimeSpan end = next < n ? rows[next].Start!.Value : audioLength;
                        if (next < n && end <= result[anchor])
                        {
                            error = $"Row {next + 1}: the Start Time must be later than the Start Time of row {anchor + 1}.";
                            return false;
                        }
                        if (blanks > 0)
                        {
                            double each = Math.Floor((end - result[anchor]).TotalSeconds / (blanks + 1));
                            if (each < 1)
                            {
                                error = $"Rows {anchor + 1} to {next}: there are too many pictures for the time between " +
                                        $"{FormatTime(result[anchor])} and {FormatTime(end)}. Each one needs at least one second.";
                                return false;
                            }
                            for (int j = 1; j <= blanks; j++)
                                result[anchor + j] = result[anchor] + TimeSpan.FromSeconds(each * j);
                        }
                        if (next >= n) break;
                        result[next] = rows[next].Start!.Value;
                        anchor = next;
                    }
                }
            }

            // Rows that would start after the end of the audio are not used, but a Start Time
            // typed there is a mistake
            for (int i = 1; i < n; i++)
            {
                if (rows[i].Start != null && rows[i].Start >= audioLength)
                {
                    error = $"Row {i + 1}: the Start Time is at or after the end of the audio ({FormatTime(audioLength)}).";
                    return false;
                }
                if (result[i] < audioLength && result[i] <= result[i - 1])
                {
                    error = $"Row {i + 1}: the Start Time must be later than the Start Time of row {i}.";
                    return false;
                }
            }

            starts = [.. result];
            return true;
        }

        private void GrdFiles_CellEndEdit(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex == colDuration.Index && e.RowIndex >= 0)
            {
                // A typed Duration is kept; clearing the cell gives the program's own value back
                var cell = grdFiles.Rows[e.RowIndex].Cells[colDuration.Index];
                cell.Tag = string.IsNullOrWhiteSpace(cell.Value?.ToString()) ? null : "typed";
            }
            ScheduleRecalculateDurations();
            if (e.ColumnIndex == colDuration.Index) return;
            if (e.ColumnIndex != colStart.Index || e.RowIndex < 0) return;

            var dataRows = GetGridDataRows();
            if (dataRows.Count < 2) return;

            int editedListIdx = dataRows.FindIndex(r => r.Index == e.RowIndex);
            if (editedListIdx < 0) return;

            // Keep rows in Start Time order: the edited image moves together with its new time.
            // A row with a blank Start Time follows the row above it, so it moves along with it.
            // A typed Duration belongs to its file and moves too.
            var snapshot = new List<(string File, string Start, string Duration, object? Tag, TimeSpan T)>();
            var lastT = TimeSpan.Zero;
            foreach (var r in dataRows)
            {
                string startText = r.Cells[colStart.Index].Value?.ToString() ?? "";
                if (TryParseTime(startText, out var t)) lastT = t;
                var durCell = r.Cells[colDuration.Index];
                snapshot.Add((r.Cells[colFile.Index].Value?.ToString() ?? "", startText,
                    durCell.Value?.ToString() ?? "", durCell.Tag, lastT));
            }

            var sortedOrder = Enumerable.Range(0, snapshot.Count).OrderBy(i => snapshot[i].T).ToList();

            // Already sorted — nothing to do
            if (sortedOrder.SequenceEqual(Enumerable.Range(0, snapshot.Count))) return;

            // Rewrite rows in sorted order
            _gridUpdating = true;
            try
            {
                var sorted = sortedOrder.Select(i => snapshot[i]).ToList();
                for (int i = 0; i < sorted.Count; i++)
                {
                    dataRows[i].Cells[colFile.Index].Value = sorted[i].File;
                    dataRows[i].Cells[colStart.Index].Value = sorted[i].Start;
                    dataRows[i].Cells[colDuration.Index].Value = sorted[i].Duration;
                    dataRows[i].Cells[colDuration.Index].Tag = sorted[i].Tag;
                }

                // Follow the edited row to its new position
                int newIdx = sortedOrder.IndexOf(editedListIdx);
                if (newIdx >= 0)
                {
                    grdFiles.CurrentCell = grdFiles.Rows[newIdx].Cells[0];
                    RefreshMultipleState();
                }
            }
            finally
            {
                _gridUpdating = false;
            }
        }

        private void GrdFiles_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.ColumnIndex != colFile.Index || e.Value is not string fullPath || string.IsNullOrEmpty(fullPath))
                return;

            // A relative path (typed while no MP3 was chosen) would be resolved against the
            // working directory, not the MP3 folder: show it as typed.
            if (!Path.IsPathFullyQualified(fullPath)) return;

            string? mp3Folder = Path.GetDirectoryName(txtMP3File.Text.Trim());
            if (string.IsNullOrEmpty(mp3Folder)) return;

            try
            {
                string relative = Path.GetRelativePath(mp3Folder, fullPath);
                if (!relative.StartsWith(".."))
                {
                    e.Value = relative;
                    e.FormattingApplied = true;
                }
            }
            catch { }
        }

        /// <summary>
        /// The File column stores full paths and only displays them relative to the MP3 folder
        /// (see <see cref="GrdFiles_CellFormatting"/>). Turns a typed or edited relative path
        /// ("one.jpg", "Images\one.jpg") back into a full path based on the MP3 folder.
        /// </summary>
        private void GrdFiles_CellParsing(object? sender, DataGridViewCellParsingEventArgs e)
        {
            if (e.ColumnIndex != colFile.Index || e.Value is not string typed) return;

            // "Copy as path" in Explorer adds quotes
            typed = typed.Trim().Trim('"').Trim();
            e.Value = typed;
            e.ParsingApplied = true;
            if (typed.Length == 0 || Path.IsPathFullyQualified(typed)) return;

            string? mp3Folder = Path.GetDirectoryName(txtMP3File.Text.Trim());
            if (string.IsNullOrEmpty(mp3Folder)) return;

            try
            {
                e.Value = Path.GetFullPath(typed, mp3Folder);
            }
            catch { }
        }

        private static void GrdFiles_DragEnter(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                e.Effect = DragDropEffects.Copy;
        }

        private void GrdFiles_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files) return;

            int? firstAdded = null;

            foreach (string file in files)
            {
                string ext = Path.GetExtension(file);
                if (!ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                    !VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                // Find the first row with no file, or add a new one
                DataGridViewRow? emptyRow = grdFiles.Rows
                    .Cast<DataGridViewRow>()
                    .FirstOrDefault(r => !r.IsNewRow &&
                                        string.IsNullOrWhiteSpace(r.Cells[colFile.Index].Value?.ToString()));

                int rowIdx;
                if (emptyRow != null)
                {
                    emptyRow.Cells[colFile.Index].Value = file;
                    rowIdx = emptyRow.Index;
                }
                else
                {
                    rowIdx = grdFiles.Rows.Add();
                    grdFiles.Rows[rowIdx].Cells[colFile.Index].Value = file;
                }

                firstAdded ??= rowIdx;
            }

            if (firstAdded.HasValue)
            {
                grdFiles.CurrentCell = grdFiles.Rows[firstAdded.Value].Cells[0];
                RefreshMultipleState();
            }
        }

        private void TabImage_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (tabImage.SelectedTab != tabMultiple) return;

            string imagePath = cboImageFile.Text.Trim();
            if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath)) return;

            bool hasData = grdFiles.Rows.Cast<DataGridViewRow>().Any(r => !r.IsNewRow);
            if (hasData) return;

            int newRowIdx = grdFiles.Rows.Add(imagePath, "0:00", "");
            grdFiles.CurrentCell = grdFiles.Rows[newRowIdx].Cells[0];
            RefreshMultipleState();
        }

        private void RefreshMultipleState()
        {
            UpdateMultipleButtons();
            string? file = grdFiles.CurrentRow?.Cells[colFile.Index].Value?.ToString();
            LoadImagePreview(file ?? "", pictureBox2);
        }

        private void UpdateMultipleButtons()
        {
            int idx = grdFiles.CurrentRow?.Index ?? -1;
            int lastData = grdFiles.Rows.Cast<DataGridViewRow>().Count(r => !r.IsNewRow) - 1;
            btnMoveUp.Enabled = idx > 0 && idx <= lastData;
            btnMoveDown.Enabled = idx >= 0 && idx < lastData;
            btnDelete.Enabled = idx >= 0 && idx <= lastData;
        }

        private void BtnAdd_Click(object? sender, EventArgs e)
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Add Image or Video Files",
                Filter = ImageVideoFilter,
                Multiselect = true,
                InitialDirectory = GetBrowseFolder(LastGridFile()) ?? GetBrowseFolder(txtMP3File.Text) ?? ""
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;

            int? firstAdded = null;
            foreach (string file in dlg.FileNames)
            {
                int idx = grdFiles.Rows.Add(file, "", "");
                firstAdded ??= idx;
            }

            if (firstAdded.HasValue)
            {
                grdFiles.CurrentCell = grdFiles.Rows[firstAdded.Value].Cells[0];
                RefreshMultipleState();
            }
        }

        private void CmdMoveUp_Click(object? sender, EventArgs e)
        {
            int idx = grdFiles.CurrentRow?.Index ?? -1;
            if (idx <= 0) return;
            SwapRows(idx, idx - 1);
            grdFiles.CurrentCell = grdFiles.Rows[idx - 1].Cells[0];
            RefreshMultipleState();
        }

        private void CmdMoveDown_Click(object? sender, EventArgs e)
        {
            int idx = grdFiles.CurrentRow?.Index ?? -1;
            int lastData = grdFiles.Rows.Cast<DataGridViewRow>().Count(r => !r.IsNewRow) - 1;
            if (idx < 0 || idx >= lastData) return;
            SwapRows(idx, idx + 1);
            grdFiles.CurrentCell = grdFiles.Rows[idx + 1].Cells[0];
            RefreshMultipleState();
        }

        /// <summary>
        /// Swaps only the files: the time slots (Start Time, and so Duration) stay in place, so
        /// moving an image up/down changes which image is shown when, not the timing itself.
        /// </summary>
        private void SwapRows(int a, int b)
        {
            (grdFiles.Rows[a].Cells[colFile.Index].Value,
             grdFiles.Rows[b].Cells[colFile.Index].Value) =
            (grdFiles.Rows[b].Cells[colFile.Index].Value,
             grdFiles.Rows[a].Cells[colFile.Index].Value);
            ScheduleRecalculateDurations(); // a video shows its own length
        }

        private void CmdDelete_Click(object? sender, EventArgs e)
        {
            int idx = grdFiles.CurrentRow?.Index ?? -1;
            if (idx < 0) return;
            grdFiles.Rows.RemoveAt(idx);
            // Move selection to the row that slid into this position, or the one above
            int lastData = grdFiles.Rows.Cast<DataGridViewRow>().Count(r => !r.IsNewRow) - 1;
            if (lastData >= 0)
                grdFiles.CurrentCell = grdFiles.Rows[Math.Min(idx, lastData)].Cells[0];
            RefreshMultipleState();
        }

        private void BtnOpenFile_Click(object? sender, EventArgs e)
        {
            string mp4 = txtMP4File.Text.Trim();
            if (!File.Exists(mp4))
            {
                MessageBox.Show("File not found.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // SweWolf Media Player if it is found, else the program Windows has for the file
            MediaPlayerLauncher.Play(mp4);
        }

        // Right-click on Open File > Open With...: the Windows "Open with" dialog
        private void MenuOpenWith_Click(object? sender, EventArgs e)
        {
            string mp4 = txtMP4File.Text.Trim();
            if (!File.Exists(mp4))
            {
                MessageBox.Show("File not found.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            MediaPlayerLauncher.OpenWithDialog(mp4);
        }

        private void BtnOpenFolder_Click(object? sender, EventArgs e)
        {
            string mp4 = txtMP4File.Text.Trim();
            string? folder = string.IsNullOrEmpty(mp4) ? null : Path.GetDirectoryName(Path.GetFullPath(mp4));
            if (string.IsNullOrEmpty(folder))
            {
                MessageBox.Show("There is no output file yet.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!Directory.Exists(folder))
            {
                MessageBox.Show($"The folder \"{folder}\" does not exist yet.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // SweWolf File Explorer if it is found, else the Windows Explorer; the MP4 is selected in both
            FolderOpener.Open(folder, mp4);
        }

        private void BtnOpenLogFile_Click(object? sender, EventArgs e)
        {
            if (_lastLogFile == null || !File.Exists(_lastLogFile))
            {
                MessageBox.Show("Log file not found.", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Process.Start(new ProcessStartInfo(_lastLogFile) { UseShellExecute = true });
        }

        private void menuViewHelp_Click(object? sender, EventArgs e) => HelpFiles.OpenHelp(AppTitle);

        private void menuOpenFFmpegCallLog_Click(object? sender, EventArgs e)
        {
            if (!File.Exists(LogFiles.FFmpegCallsLogFile))
            {
                MessageBox.Show("No FFmpeg calls have been logged yet. The log is created at the first conversion.",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Process.Start(new ProcessStartInfo(LogFiles.FFmpegCallsLogFile) { UseShellExecute = true });
        }

        private void menuOpenLogFolder_Click(object? sender, EventArgs e)
        {
            // Created if missing, so Explorer always opens the right folder (empty before the first conversion)
            Directory.CreateDirectory(LogFiles.LogFolder);
            Process.Start("explorer.exe", $"\"{LogFiles.LogFolder}\"");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathName(string lpszLongPath,
            System.Text.StringBuilder lpszShortPath, uint cchBuffer);

        // Returns the 8.3 short path (always ASCII) so FFmpeg receives no Unicode in arguments.
        // Falls back to the original path if short names are unavailable on the volume.
        private static string FfmpegPath(string path)
        {
            var sb = new System.Text.StringBuilder(512);
            uint n = GetShortPathName(path, sb, (uint)sb.Capacity);
            return (n > 0 && n < sb.Capacity) ? sb.ToString() : path;
        }

        private static string? FindFFmpeg()
        {
            // 1. Next to the executable
            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local)) return local;

            // 2. System PATH
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }

            // 3. Common install location
            string common = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "FFmpeg", "bin", "ffmpeg.exe");
            if (File.Exists(common)) return common;

            return null;
        }
    }
}
