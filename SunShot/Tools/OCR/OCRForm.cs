#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ShareX
{
    public partial class OCRForm : Form
    {
        public OCROptions Options { get; set; }
        public string Result { get; private set; }
        public bool SourceReplaced { get; private set; }

        private readonly bool _french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
        private Bitmap _bmpSource;
        private OCRResult _lastResult;
        private bool _loaded;
        private bool _updatingControls;
        private bool _busy;
        private bool _selectingRegion;
        private int _requestGeneration;
        private CancellationTokenSource _activeCts;

        private ToolStrip _toolStrip;
        private ToolStripButton _tsbSelectRegion;
        private ToolStripButton _tsbOpenImage;
        private ToolStripButton _tsbPaste;
        private ToolStripComboBox _tscbEngine;
        private ToolStripComboBox _tscbLanguages;
        private CheckBox _chkSingleLine;
        private ToolStripControlHost _hostSingleLine;
        private CheckBox _chkSeparateParagraphs;
        private ToolStripControlHost _hostSeparateParagraphs;
        private ToolStripButton _tsbCopyAll;
        private ToolStripSplitButton _tssbServices;

        private SplitContainerCustomSplitter _splitContainer;
        private OCRPreviewControl _preview;
        private Panel _resultPanel;
        private TextBox _txtResult;

        private StatusStrip _statusStrip;
        private ToolStripStatusLabel _lblStatus;
        private ToolStripStatusLabel _lblFeedback;
        private readonly System.Windows.Forms.Timer _feedbackTimer;
        private readonly ToolTip _controlToolTip;

        private sealed class EngineChoice
        {
            public OCREngine Engine { get; }
            public string Label { get; }

            public EngineChoice(OCREngine engine, string label)
            {
                Engine = engine;
                Label = label;
            }

            public override string ToString() => Label;
        }

        public OCRForm(Bitmap bmp, OCROptions options)
        {
            _bmpSource = bmp != null ? (Bitmap)bmp.Clone() : null;
            Options = options ?? new OCROptions();
            Options.Normalize();

            _controlToolTip = new ToolTip { InitialDelay = 300, AutoPopDelay = 5000 };
            _feedbackTimer = new System.Windows.Forms.Timer { Interval = 3500 };
            _feedbackTimer.Tick += (s, e) =>
            {
                _feedbackTimer.Stop();
                if (!IsDisposed)
                {
                    _lblFeedback.Text = "";
                }
            };

            InitializeComponent();
            ApplyDpiBaseSizes();
            BuildLayout();
            ApplyLocalizedText();
            ShareXResources.ApplyTheme(this, true);
            ApplyCustomThemeTouches();
            PopulateControls();
            RestoreWindowGeometry();

            if (_bmpSource != null)
            {
                _preview.SetImage(_bmpSource);
            }

            _loaded = true;
            UpdateControls();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CancelActiveRequest();
                _feedbackTimer.Dispose();
                _controlToolTip.Dispose();
                components?.Dispose();
                _bmpSource?.Dispose();
                _bmpSource = null;
            }

            base.Dispose(disposing);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveWindowGeometry();
            CancelActiveRequest();
            base.OnFormClosing(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Escape:
                    if (_tscbEngine.DroppedDown || _tscbLanguages.DroppedDown || _tssbServices.DropDown.Visible)
                    {
                        return base.ProcessCmdKey(ref msg, keyData);
                    }
                    if (_busy)
                    {
                        CancelActiveRequest();
                        SetBusy(false);
                        _lblStatus.Text = T("Cancelled.", "Annulé.");
                        return true;
                    }
                    Close();
                    return true;

                case Keys.Control | Keys.Shift | Keys.C:
                    if (!string.IsNullOrEmpty(_txtResult.Text))
                    {
                        CopyAllText();
                    }
                    return true;

                case Keys.Control | Keys.C:
                    if (!_txtResult.Focused && _preview.SelectedRegions.Count > 0 && _lastResult != null)
                    {
                        CopySelectedPreviewRegions();
                        return true;
                    }
                    break;

                case Keys.Control | Keys.R:
                    if (!_busy && !_selectingRegion)
                    {
                        _ = SelectRegionAsync();
                    }
                    return true;

                case Keys.Control | Keys.O:
                    if (!_busy && !_selectingRegion)
                    {
                        _ = OpenImageAsync();
                    }
                    return true;

                case Keys.Control | Keys.V:
                    if (!_busy && !_selectingRegion)
                    {
                        bool pasteImageEvenInTextBox = false;
                        try
                        {
                            pasteImageEvenInTextBox = Clipboard.ContainsImage() && !Clipboard.ContainsText();
                        }
                        catch
                        {
                        }

                        if (!_txtResult.Focused || pasteImageEvenInTextBox)
                        {
                            _ = PasteImageAsync();
                            return true;
                        }
                    }
                    break;

                case Keys.F5:
                    if (!_busy && !_selectingRegion && _bmpSource != null)
                    {
                        _ = RunOcrAsync(_bmpSource);
                    }
                    return true;

                case Keys.Control | Keys.D0:
                case Keys.Control | Keys.NumPad0:
                    _preview.ResetZoom();
                    return true;

                case Keys.Control | Keys.D1:
                case Keys.Control | Keys.NumPad1:
                    _preview.ZoomActualSize();
                    return true;

                case Keys.Control | Keys.Oemplus:
                case Keys.Control | Keys.Add:
                    _preview.ZoomIn();
                    return true;

                case Keys.Control | Keys.OemMinus:
                case Keys.Control | Keys.Subtract:
                    _preview.ZoomOut();
                    return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private string T(string en, string fr) => _french ? fr : en;

        private int ScalePx(int px) => LogicalToDeviceUnits(px);

        private void ApplyDpiBaseSizes()
        {
            MinimumSize = new Size(ScalePx(720), ScalePx(460));
            ClientSize = new Size(ScalePx(960), ScalePx(600));
        }

        private void BuildLayout()
        {
            _toolStrip = new ToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                RenderMode = ToolStripRenderMode.System,
                CanOverflow = true,
                Padding = new Padding(4, 2, 4, 2)
            };

            _tsbSelectRegion = new ToolStripButton
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AccessibleName = "Select region"
            };
            _tsbSelectRegion.Click += async (s, e) => await SelectRegionAsync();

            _tsbOpenImage = new ToolStripButton
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AccessibleName = "Open image"
            };
            _tsbOpenImage.Click += async (s, e) => await OpenImageAsync();

            _tsbPaste = new ToolStripButton
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                AccessibleName = "Paste image"
            };
            _tsbPaste.Click += async (s, e) => await PasteImageAsync();

            _tscbEngine = new ToolStripComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = ScalePx(108),
                AccessibleName = "OCR engine"
            };
            _tscbEngine.SelectedIndexChanged += async (s, e) => await OnEngineChangedAsync();

            _tscbLanguages = new ToolStripComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = ScalePx(130),
                AccessibleName = "Windows OCR language"
            };
            _tscbLanguages.SelectedIndexChanged += async (s, e) => await OnLanguageChangedAsync();

            _chkSingleLine = new CheckBox
            {
                AutoSize = true,
                BackColor = Color.Transparent,
                Margin = new Padding(4, 2, 4, 2),
                AccessibleName = "Single line"
            };
            _chkSingleLine.CheckedChanged += (s, e) => OnSingleLineToggled();
            _hostSingleLine = new ToolStripControlHost(_chkSingleLine)
            {
                BackColor = Color.Transparent,
                Margin = new Padding(4, 0, 4, 0)
            };

            _chkSeparateParagraphs = new CheckBox
            {
                AutoSize = true,
                BackColor = Color.Transparent,
                Margin = new Padding(4, 2, 4, 2),
                AccessibleName = "Separate paragraphs"
            };
            _chkSeparateParagraphs.CheckedChanged += (s, e) => OnSeparateParagraphsToggled();
            _hostSeparateParagraphs = new ToolStripControlHost(_chkSeparateParagraphs)
            {
                BackColor = Color.Transparent,
                Margin = new Padding(4, 0, 4, 0)
            };

            _tssbServices = new ToolStripSplitButton
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Alignment = ToolStripItemAlignment.Right,
                AccessibleName = "Open service link"
            };
            _tssbServices.ButtonClick += (s, e) => OpenSelectedServiceLink();

            _tsbCopyAll = new ToolStripButton
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Alignment = ToolStripItemAlignment.Right,
                AccessibleName = "Copy all"
            };
            _tsbCopyAll.Click += (s, e) => CopyAllText();

            _toolStrip.Items.AddRange(new ToolStripItem[]
            {
                _tsbSelectRegion,
                _tsbOpenImage,
                _tsbPaste,
                new ToolStripSeparator(),
                _tscbEngine,
                _tscbLanguages,
                new ToolStripSeparator(),
                _hostSingleLine,
                _hostSeparateParagraphs,
                _tssbServices,
                _tsbCopyAll
            });

            _splitContainer = new SplitContainerCustomSplitter();
            ((System.ComponentModel.ISupportInitialize)_splitContainer).BeginInit();
            _splitContainer.Dock = DockStyle.Fill;
            _splitContainer.Size = new Size(ScalePx(960), ScalePx(520));
            _splitContainer.Orientation = Orientation.Vertical;
            _splitContainer.SplitterWidth = ScalePx(5);
            _splitContainer.Panel1MinSize = ScalePx(220);
            _splitContainer.Panel2MinSize = ScalePx(200);
            _splitContainer.SplitterDistance = ScalePx(528);
            ((System.ComponentModel.ISupportInitialize)_splitContainer).EndInit();

            _preview = new OCRPreviewControl
            {
                Dock = DockStyle.Fill,
                AccessibleName = "OCR image preview"
            };
            _preview.RegionClicked += OnPreviewRegionClicked;
            _preview.SelectionChanged += OnPreviewSelectionChanged;
            _splitContainer.Panel1.Controls.Add(_preview);

            _resultPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(8)
            };

            _txtResult = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                BorderStyle = System.Windows.Forms.BorderStyle.None,
                Font = new Font("Segoe UI", 10f, FontStyle.Regular),
                AccessibleName = "OCR result text"
            };
            _txtResult.SupportSelectAll();
            _txtResult.TextChanged += OnResultTextChanged;
            _resultPanel.Controls.Add(_txtResult);
            _splitContainer.Panel2.Controls.Add(_resultPanel);

            _statusStrip = new StatusStrip
            {
                Dock = DockStyle.Bottom,
                SizingGrip = false,
                ShowItemToolTips = true
            };

            _lblStatus = new ToolStripStatusLabel
            {
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoToolTip = true
            };

            _lblFeedback = new ToolStripStatusLabel
            {
                TextAlign = ContentAlignment.MiddleRight,
                AutoToolTip = true
            };

            _statusStrip.Items.Add(_lblStatus);
            _statusStrip.Items.Add(_lblFeedback);

            Controls.Add(_splitContainer);
            Controls.Add(_toolStrip);
            Controls.Add(_statusStrip);
        }

        private void ApplyLocalizedText()
        {
            Text = T("SunShot - OCR", "SunShot - Reconnaissance de texte");

            _tsbSelectRegion.Text = T("Region", "Zone");
            _tsbSelectRegion.ToolTipText = T("Select a screen region (Ctrl+R)", "Sélectionner une zone de l'écran (Ctrl+R)");

            _tsbOpenImage.Text = T("Open", "Ouvrir");
            _tsbOpenImage.ToolTipText = T("Open an image file (Ctrl+O)", "Ouvrir un fichier image (Ctrl+O)");

            _tsbPaste.Text = T("Paste", "Coller");
            _tsbPaste.ToolTipText = T("Paste an image from the clipboard (Ctrl+V)", "Coller une image depuis le presse-papiers (Ctrl+V)");

            _chkSingleLine.Text = T("Single line", "1 ligne");
            _controlToolTip.SetToolTip(_chkSingleLine, T("Join all lines into a single line", "Tout regrouper sur une seule ligne"));

            _chkSeparateParagraphs.Text = T("Paragraphs", "Paragraphes");
            _controlToolTip.SetToolTip(_chkSeparateParagraphs, T("Insert blank lines between paragraphs", "Séparer les paragraphes par une ligne vide"));

            _tsbCopyAll.Text = T("Copy all", "Tout copier");
            _tsbCopyAll.ToolTipText = T("Copy all text to clipboard (Ctrl+Shift+C)", "Copier tout le texte dans le presse-papiers (Ctrl+Maj+C)");

            _preview.BusyMessage = T("Reading text...", "Lecture du texte...");
        }

        private void ApplyCustomThemeTouches()
        {
            ShareXTheme theme = ShareXResources.Theme;
            if (theme == null) return;

            _splitContainer.SplitterColor = theme.BackgroundColor;
            _splitContainer.SplitterLineColor = theme.BorderColor;
            _resultPanel.BackColor = theme.DarkBackgroundColor;
            _txtResult.BackColor = theme.DarkBackgroundColor;
            _txtResult.ForeColor = theme.TextColor;
            _chkSingleLine.BackColor = Color.Transparent;
            _chkSingleLine.ForeColor = theme.TextColor;
            _chkSeparateParagraphs.BackColor = Color.Transparent;
            _chkSeparateParagraphs.ForeColor = theme.TextColor;
            _statusStrip.BackColor = theme.BackgroundColor;
            _statusStrip.ForeColor = theme.TextColor;
            _lblStatus.ForeColor = theme.TextColor;
            _lblFeedback.ForeColor = theme.TextColor;
        }

        private void PopulateControls()
        {
            _updatingControls = true;
            try
            {
                _tscbEngine.Items.Clear();
                _tscbEngine.Items.Add(new EngineChoice(OCREngine.PaddleOCR, "PaddleOCR"));
                _tscbEngine.Items.Add(new EngineChoice(OCREngine.WindowsOCR, "Windows OCR"));
                _tscbEngine.SelectedIndex = Options.Engine == OCREngine.WindowsOCR ? 1 : 0;

                PopulateWindowsLanguages();
                UpdateLanguageVisibility();

                _chkSingleLine.Checked = Options.SingleLine;
                _chkSeparateParagraphs.Checked = !Options.SingleLine && Options.SeparateParagraphs;

                if (Helpers.IsDefaultSettings(Options.ServiceLinks, OCROptions.DefaultServiceLinks, (x, y) => x.Name == y.Name))
                {
                    Options.ServiceLinks = OCROptions.DefaultServiceLinks;
                }
                Options.Normalize();
                RebuildServiceLinksMenu();
            }
            finally
            {
                _updatingControls = false;
            }
        }

        private void PopulateWindowsLanguages()
        {
            _tscbLanguages.Items.Clear();
            OCRLanguage[] languages = OCRHelper.AvailableLanguages;

            if (languages.Length > 0)
            {
                _tscbLanguages.Items.AddRange(languages);

                int index = Array.FindIndex(languages, x => x.LanguageTag.Equals(Options.Language, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && !string.IsNullOrEmpty(Options.Language))
                {
                    string prefix = Options.Language.Split('-')[0] + "-";
                    index = Array.FindIndex(languages, x => x.LanguageTag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                }

                _tscbLanguages.SelectedIndex = index >= 0 ? index : 0;
            }
        }

        private void UpdateLanguageVisibility()
        {
            _tscbLanguages.Visible = Options.Engine == OCREngine.WindowsOCR;
        }

        private void RebuildServiceLinksMenu()
        {
            _tssbServices.DropDownItems.Clear();

            if (Options.ServiceLinks != null && Options.ServiceLinks.Count > 0)
            {
                Options.Normalize();
                for (int i = 0; i < Options.ServiceLinks.Count; i++)
                {
                    int idx = i;
                    ServiceLink link = Options.ServiceLinks[i];
                    ToolStripMenuItem item = new ToolStripMenuItem(link.Name)
                    {
                        Checked = i == Options.SelectedServiceLink
                    };
                    item.Click += (s, e) =>
                    {
                        Options.SelectedServiceLink = idx;
                        RebuildServiceLinksMenu();
                        OpenSelectedServiceLink();
                    };
                    _tssbServices.DropDownItems.Add(item);
                }

                _tssbServices.DropDownItems.Add(new ToolStripSeparator());
                ServiceLink active = Options.ServiceLinks[Options.SelectedServiceLink];
                _tssbServices.Text = active.Name;
                _tssbServices.ToolTipText = T($"Open in {active.Name}", $"Ouvrir dans {active.Name}");
            }
            else
            {
                _tssbServices.Text = T("Services", "Services");
                _tssbServices.ToolTipText = T("Configure service links", "Configurer les liens de service");
            }

            ToolStripMenuItem editItem = new ToolStripMenuItem(T("Edit services...", "Modifier les services..."));
            editItem.Click += (s, e) => EditServices();
            _tssbServices.DropDownItems.Add(editItem);
        }

        private void RestoreWindowGeometry()
        {
            if (Options.WindowWidth >= MinimumSize.Width && Options.WindowHeight >= MinimumSize.Height)
            {
                Size = new Size(Options.WindowWidth, Options.WindowHeight);
            }

            int desiredSplitter = Options.SplitterDistance > 0
                ? Options.SplitterDistance
                : (int)(ClientSize.Width * 0.55);

            ApplySafeSplitterDistance(desiredSplitter);
        }

        private void ApplySafeSplitterDistance(int desired)
        {
            int max = Math.Max(_splitContainer.Panel1MinSize, _splitContainer.Width - _splitContainer.Panel2MinSize - _splitContainer.SplitterWidth);
            if (max >= _splitContainer.Panel1MinSize)
            {
                _splitContainer.SplitterDistance = Math.Clamp(desired, _splitContainer.Panel1MinSize, max);
            }
        }

        private void SaveWindowGeometry()
        {
            if (WindowState == FormWindowState.Normal)
            {
                Options.WindowWidth = Size.Width;
                Options.WindowHeight = Size.Height;
                Options.SplitterDistance = _splitContainer.SplitterDistance;
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            if (!IsDisposed)
            {
                _preview.IsBusy = busy;
                UpdateControls();
            }
        }

        private void UpdateControls()
        {
            if (IsDisposed) return;

            Cursor = _busy ? Cursors.WaitCursor : Cursors.Default;
            bool idle = !_busy && !_selectingRegion;

            _tsbSelectRegion.Enabled = idle;
            _tsbOpenImage.Enabled = idle;
            _tsbPaste.Enabled = idle;
            _tscbEngine.Enabled = idle;
            _tscbLanguages.Enabled = idle && _tscbLanguages.Items.Count > 0;
            _chkSingleLine.Enabled = !_busy;
            _chkSeparateParagraphs.Enabled = !_busy && !Options.SingleLine;

            bool hasText = !string.IsNullOrEmpty(Result);
            _tsbCopyAll.Enabled = hasText;
            _tssbServices.Enabled = !_busy && (hasText || (Options.ServiceLinks?.Count ?? 0) == 0);
        }

        private void CancelActiveRequest()
        {
            Interlocked.Increment(ref _requestGeneration);
            CancellationTokenSource old = Interlocked.Exchange(ref _activeCts, null);
            if (old != null)
            {
                try
                {
                    old.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    old.Dispose();
                }
            }
        }

        private async Task RunOcrAsync(Bitmap sourceBitmap)
        {
            if (sourceBitmap == null || IsDisposed || Disposing) return;

            CancelActiveRequest();
            int generation = Volatile.Read(ref _requestGeneration);
            CancellationTokenSource cts = new CancellationTokenSource();
            _activeCts = cts;

            OCROptions snapshot = Options.CloneSnapshot();
            SetBusy(true);
            _lblStatus.Text = T("Reading text...", "Lecture du texte...");

            using Bitmap requestBitmap = (Bitmap)sourceBitmap.Clone();

            try
            {
                OCRResult ocrResult = await OCRHelper.Recognize(requestBitmap, snapshot, cts.Token);

                if (IsDisposed || Disposing || generation != Volatile.Read(ref _requestGeneration))
                {
                    return;
                }

                _lastResult = ocrResult;
                _preview.SetRegions(ocrResult.Regions);

                string formatted = ocrResult.GetText(Options.SingleLine, Options.SeparateParagraphs);
                Result = formatted;
                _txtResult.Text = formatted;

                UpdateStatusFromResult(ocrResult);

                if (Options.AutoCopy && !string.IsNullOrEmpty(formatted))
                {
                    ClipboardHelpers.CopyText(formatted);
                    ShowFeedback(T("Copied to clipboard", "Copié dans le presse-papiers"));
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing || generation != Volatile.Read(ref _requestGeneration))
                {
                    return;
                }

                _lblStatus.Text = T("Could not read text.", "La lecture du texte a échoué.");
                ex.ShowError(false);
            }
            finally
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                    cts.Dispose();
                }

                if (!IsDisposed && !Disposing && generation == Volatile.Read(ref _requestGeneration))
                {
                    SetBusy(false);
                    _txtResult.Focus();
                    _txtResult.DeselectAll();
                }
            }
        }

        private void UpdateStatusFromResult(OCRResult result)
        {
            if (result == null)
            {
                _lblStatus.Text = "";
                _lblStatus.ToolTipText = "";
                return;
            }

            int lineCount = result.Lines.Count;
            string linesLabel = lineCount == 0
                ? T("No text found", "Aucun texte trouvé")
                : lineCount == 1
                    ? T("1 line", "1 ligne")
                    : T($"{lineCount} lines", $"{lineCount} lignes");

            string baseStatus = $"{linesLabel}, {result.ElapsedMilliseconds} ms, {result.EngineDisplayName}";
            if (!string.IsNullOrWhiteSpace(result.Notice))
            {
                _lblStatus.Text = $"{baseStatus} | {result.Notice}";
                _lblStatus.ToolTipText = result.Notice;
            }
            else
            {
                _lblStatus.Text = baseStatus;
                _lblStatus.ToolTipText = baseStatus;
            }
        }

        private void ShowFeedback(string message)
        {
            if (IsDisposed || string.IsNullOrEmpty(message)) return;
            _lblFeedback.Text = message;
            _feedbackTimer.Stop();
            _feedbackTimer.Start();
        }

        private void ReformatCurrentResult()
        {
            if (_lastResult == null) return;
            string formatted = _lastResult.GetText(Options.SingleLine, Options.SeparateParagraphs);
            Result = formatted;
            _txtResult.Text = formatted;

            if (Options.AutoCopy && !string.IsNullOrEmpty(formatted))
            {
                ClipboardHelpers.CopyText(formatted);
            }
        }

        private async void OCRForm_Shown(object sender, EventArgs e)
        {
            if (_bmpSource != null)
            {
                await RunOcrAsync(_bmpSource);
            }
            else
            {
                OCRHelper.WarmupInBackground(Options);
            }
        }

        private async Task SelectRegionAsync()
        {
            if (_busy || _selectingRegion || IsDisposed) return;

            _selectingRegion = true;
            UpdateControls();

            FormWindowState previousState = WindowState;
            try
            {
                WindowState = FormWindowState.Minimized;
                await Task.Delay(250);
                if (IsDisposed || Disposing) return;

                Bitmap regionImage = RegionCaptureTasks.GetRegionImage();
                if (IsDisposed || Disposing)
                {
                    regionImage?.Dispose();
                    return;
                }

                WindowState = previousState;

                if (regionImage != null)
                {
                    ReplaceSourceImage(regionImage);
                    await Task.Delay(100);
                    if (!IsDisposed && !Disposing)
                    {
                        _selectingRegion = false;
                        await RunOcrAsync(_bmpSource);
                    }
                }
            }
            finally
            {
                _selectingRegion = false;
                if (!IsDisposed && !Disposing)
                {
                    UpdateControls();
                }
            }
        }

        private async Task OpenImageAsync()
        {
            if (_busy || _selectingRegion || IsDisposed) return;

            string filePath = ImageHelpers.OpenImageFileDialog(this);
            if (string.IsNullOrEmpty(filePath) || IsDisposed) return;

            Bitmap loaded = ImageHelpers.LoadImage(filePath);
            if (loaded == null)
            {
                ShowFeedback(T("Could not load that image.", "Impossible de charger cette image."));
                return;
            }

            ReplaceSourceImage(loaded);
            await RunOcrAsync(_bmpSource);
        }

        private async Task PasteImageAsync()
        {
            if (_busy || _selectingRegion || IsDisposed) return;

            Bitmap clipboardImg = ClipboardHelpers.TryGetImage();
            if (clipboardImg == null)
            {
                ShowFeedback(T("No image in clipboard.", "Aucune image dans le presse-papiers."));
                return;
            }

            ReplaceSourceImage(clipboardImg);
            await RunOcrAsync(_bmpSource);
        }

        internal void ReplaceSourceImage(Bitmap newBitmap)
        {
            CancelActiveRequest();
            Bitmap old = _bmpSource;
            _bmpSource = newBitmap;
            SourceReplaced = true;
            _lastResult = null;
            Result = "";
            _txtResult.Text = "";
            _lblStatus.Text = "";
            _preview.SetImage(_bmpSource);
            old?.Dispose();
            UpdateControls();
        }

        private async Task OnEngineChangedAsync()
        {
            if (!_loaded || _updatingControls) return;
            if (_tscbEngine.SelectedItem is EngineChoice choice)
            {
                Options.Engine = choice.Engine;
                UpdateLanguageVisibility();
                UpdateControls();

                if (_bmpSource != null)
                {
                    await RunOcrAsync(_bmpSource);
                }
            }
        }

        private async Task OnLanguageChangedAsync()
        {
            if (!_loaded || _updatingControls) return;
            if (_tscbLanguages.SelectedItem is OCRLanguage lang)
            {
                Options.Language = lang.LanguageTag;
                if (Options.Engine == OCREngine.WindowsOCR && _bmpSource != null)
                {
                    await RunOcrAsync(_bmpSource);
                }
            }
        }

        private void OnSingleLineToggled()
        {
            if (!_loaded || _updatingControls) return;
            _updatingControls = true;
            try
            {
                Options.SingleLine = _chkSingleLine.Checked;
                _chkSeparateParagraphs.Checked = !Options.SingleLine && Options.SeparateParagraphs;
            }
            finally
            {
                _updatingControls = false;
            }

            UpdateControls();
            ReformatCurrentResult();
        }

        private void OnSeparateParagraphsToggled()
        {
            if (!_loaded || _updatingControls) return;
            if (!_chkSingleLine.Checked)
            {
                Options.SeparateParagraphs = _chkSeparateParagraphs.Checked;
                ReformatCurrentResult();
            }
        }

        private void OnPreviewRegionClicked(object sender, OCRTextRegion region)
        {
            if (region == null || string.IsNullOrEmpty(region.Text)) return;
            ClipboardHelpers.CopyText(region.Text);

            string previewText = region.Text.Length > 40 ? region.Text.Substring(0, 40) + "..." : region.Text;
            ShowFeedback(T($"Copied \"{previewText}\"", $"Copié « {previewText} »"));
        }

        private void OnPreviewSelectionChanged(object sender, IReadOnlyList<OCRTextRegion> selected)
        {
            if (selected == null || selected.Count == 0)
            {
                _lblFeedback.Text = "";
                return;
            }

            ShowFeedback(selected.Count == 1
                ? T("1 region selected (Ctrl+C to copy)", "1 zone sélectionnée (Ctrl+C pour copier)")
                : T($"{selected.Count} regions selected (Ctrl+C to copy)", $"{selected.Count} zones sélectionnées (Ctrl+C pour copier)"));
        }

        private void CopySelectedPreviewRegions()
        {
            if (_lastResult == null || _preview.SelectedRegions.Count == 0) return;

            int count = _preview.SelectedRegions.Count;
            string text = _lastResult.FormatSelectedRegions(_preview.SelectedRegions, Options.SingleLine, Options.SeparateParagraphs);
            if (!string.IsNullOrEmpty(text))
            {
                ClipboardHelpers.CopyText(text);
                ShowFeedback(count == 1
                    ? T("Copied 1 region", "1 zone copiée")
                    : T($"Copied {count} regions", $"{count} zones copiées"));
            }
        }

        private void CopyAllText()
        {
            if (string.IsNullOrEmpty(_txtResult.Text)) return;
            ClipboardHelpers.CopyText(_txtResult.Text);
            ShowFeedback(T("Copied all text", "Tout le texte a été copié"));
        }

        private void OpenSelectedServiceLink()
        {
            if (Options.ServiceLinks == null || Options.ServiceLinks.Count == 0)
            {
                EditServices();
                return;
            }

            Options.Normalize();
            if (!string.IsNullOrEmpty(Result))
            {
                ServiceLink link = Options.ServiceLinks[Options.SelectedServiceLink];
                link.OpenLink(Result);

                if (Options.CloseWindowAfterOpeningServiceLink)
                {
                    Close();
                }
            }
        }

        private void EditServices()
        {
            using (ServiceLinksForm form = new ServiceLinksForm(Options.ServiceLinks))
            {
                form.ShowDialog();
                Options.Normalize();
                RebuildServiceLinksMenu();
                UpdateControls();
            }
        }

        private void OnResultTextChanged(object sender, EventArgs e)
        {
            Result = _txtResult.Text.Trim();
            UpdateControls();
        }
    }
}
