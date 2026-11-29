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
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace ShareX
{
    public sealed class OCRPreviewControl : Control
    {
        private const float MaxFitZoom = 4f;
        private const float MinFitZoom = 0.02f;
        private const float MinManualZoom = 0.1f;
        private const float MaxZoom = 32f;
        private const float WheelZoomFactor = 1.25f;
        private const int ImagePadding = 12;
        private const int DragThresholdPixels = 4;

        private Bitmap _image;
        private IReadOnlyList<OCRTextRegion> _regions = Array.Empty<OCRTextRegion>();
        private readonly HashSet<OCRTextRegion> _selectedRegions = new HashSet<OCRTextRegion>();
        private OCRTextRegion _hoveredRegion;
        private OCRTextRegion _flashedRegion;
        private readonly Timer _flashTimer;
        private readonly ToolTip _toolTip;
        private string _lastToolTipText;

        private bool _isFit = true;
        private float _zoom = 1f;
        private PointF _panOffset = PointF.Empty;
        private bool _isPanning;
        private bool _spaceHeld;
        private Point _panStartMouse;
        private PointF _panStartOffset;

        private bool _leftButtonDown;
        private Point _leftDownPoint;
        private OCRTextRegion _pendingClickRegion;
        private bool _suppressNextClick;

        private bool _isBusy;
        private string _busyMessage = "Reading text...";

        public event EventHandler<OCRTextRegion> RegionClicked;
        public event EventHandler<IReadOnlyList<OCRTextRegion>> SelectionChanged;

        public OCRPreviewControl()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint |
                     ControlStyles.Selectable, true);
            TabStop = true;

            _toolTip = new ToolTip
            {
                InitialDelay = 250,
                ReshowDelay = 100,
                AutoPopDelay = 6000,
                ShowAlways = true
            };

            _flashTimer = new Timer { Interval = 300 };
            _flashTimer.Tick += (s, e) =>
            {
                _flashTimer.Stop();
                _flashedRegion = null;
                Invalidate();
            };
        }

        public IReadOnlyList<OCRTextRegion> SelectedRegions => _selectedRegions.ToList();

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy != value)
                {
                    _isBusy = value;
                    Invalidate();
                }
            }
        }

        public string BusyMessage
        {
            get => _busyMessage;
            set
            {
                _busyMessage = string.IsNullOrEmpty(value) ? "Reading text..." : value;
                if (_isBusy) Invalidate();
            }
        }

        public void SetImage(Bitmap bitmap)
        {
            _image = bitmap;
            _regions = Array.Empty<OCRTextRegion>();
            _selectedRegions.Clear();
            _hoveredRegion = null;
            _flashedRegion = null;
            _pendingClickRegion = null;
            _leftButtonDown = false;
            _isPanning = false;
            _flashTimer.Stop();
            ClearToolTip();
            ResetZoom();
        }

        public void SetRegions(IReadOnlyList<OCRTextRegion> regions)
        {
            _regions = regions ?? Array.Empty<OCRTextRegion>();
            _selectedRegions.Clear();
            _hoveredRegion = null;
            _flashedRegion = null;
            _pendingClickRegion = null;
            _flashTimer.Stop();
            ClearToolTip();
            Invalidate();
        }

        public void ClearSelection()
        {
            if (_selectedRegions.Count > 0)
            {
                _selectedRegions.Clear();
                SelectionChanged?.Invoke(this, Array.Empty<OCRTextRegion>());
                Invalidate();
            }
        }

        public void ResetZoom()
        {
            _isFit = true;
            _panOffset = PointF.Empty;
            _zoom = ComputeFitZoom();
            Invalidate();
        }

        public void ZoomActualSize()
        {
            if (_image == null) return;
            _isFit = false;
            _zoom = 1f;
            _panOffset = PointF.Empty;
            Invalidate();
        }

        public void ZoomIn()
        {
            ZoomAt(new PointF(Width * 0.5f, Height * 0.5f), WheelZoomFactor);
        }

        public void ZoomOut()
        {
            ZoomAt(new PointF(Width * 0.5f, Height * 0.5f), 1f / WheelZoomFactor);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _flashTimer.Dispose();
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_isFit)
            {
                _zoom = ComputeFitZoom();
                _panOffset = PointF.Empty;
            }
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space)
            {
                _spaceHeld = true;
                UpdateCursor();
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (e.KeyCode == Keys.Space)
            {
                _spaceHeld = false;
                UpdateCursor();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_image == null || e.Delta == 0) return;

            float factor = e.Delta > 0 ? WheelZoomFactor : (1f / WheelZoomFactor);
            ZoomAt(e.Location, factor);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left)
            {
                _suppressNextClick = true;
                _pendingClickRegion = null;
                ResetZoom();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            if (_image == null) return;

            if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && _spaceHeld))
            {
                StartPan(e.Location);
                return;
            }

            if (e.Button == MouseButtons.Left)
            {
                if (e.Clicks >= 2)
                {
                    _suppressNextClick = true;
                    _pendingClickRegion = null;
                    return;
                }

                _suppressNextClick = false;
                _leftButtonDown = true;
                _leftDownPoint = e.Location;
                _pendingClickRegion = HitTestRegion(e.Location);
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (_leftButtonDown && !_isPanning && !_isFit)
            {
                int dx = Math.Abs(e.X - _leftDownPoint.X);
                int dy = Math.Abs(e.Y - _leftDownPoint.Y);
                if (dx >= DragThresholdPixels || dy >= DragThresholdPixels)
                {
                    _pendingClickRegion = null;
                    StartPan(_leftDownPoint);
                }
            }

            if (_isPanning)
            {
                _panOffset = new PointF(
                    _panStartOffset.X + (e.X - _panStartMouse.X),
                    _panStartOffset.Y + (e.Y - _panStartMouse.Y));
                Invalidate();
                return;
            }

            OCRTextRegion hit = HitTestRegion(e.Location);
            if (!ReferenceEquals(hit, _hoveredRegion))
            {
                _hoveredRegion = hit;
                UpdateCursor();
                UpdateToolTip(hit);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);

            bool wasPanning = _isPanning;
            bool wasLeftDown = _leftButtonDown;
            OCRTextRegion clickedRegion = _pendingClickRegion;
            bool suppressed = _suppressNextClick;

            _isPanning = false;
            _leftButtonDown = false;
            _pendingClickRegion = null;
            _suppressNextClick = false;
            Capture = false;
            UpdateCursor();

            if (e.Button != MouseButtons.Left || !wasLeftDown || wasPanning || suppressed)
            {
                return;
            }

            if (clickedRegion != null)
            {
                if ((ModifierKeys & Keys.Control) == Keys.Control)
                {
                    if (!_selectedRegions.Add(clickedRegion))
                    {
                        _selectedRegions.Remove(clickedRegion);
                    }

                    SelectionChanged?.Invoke(this, _selectedRegions.ToList());
                    Invalidate();
                }
                else
                {
                    if (_selectedRegions.Count > 0)
                    {
                        _selectedRegions.Clear();
                        SelectionChanged?.Invoke(this, Array.Empty<OCRTextRegion>());
                    }

                    _flashedRegion = clickedRegion;
                    _flashTimer.Stop();
                    _flashTimer.Start();
                    Invalidate();
                    RegionClicked?.Invoke(this, clickedRegion);
                }
            }
            else
            {
                ClearSelection();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredRegion != null)
            {
                _hoveredRegion = null;
                UpdateCursor();
                ClearToolTip();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            ShareXTheme theme = ShareXResources.Theme;
            Color bgColor = theme != null ? theme.DarkBackgroundColor : SystemColors.ControlDark;
            Color textColor = theme != null ? theme.TextColor : SystemColors.ControlText;
            Color borderColor = theme != null ? theme.BorderColor : SystemColors.ActiveBorder;

            using (SolidBrush bg = new SolidBrush(bgColor))
            {
                g.FillRectangle(bg, ClientRectangle);
            }

            if (_image != null && _image.Width > 0 && _image.Height > 0)
            {
                RectangleF dest = GetImageRect();
                float activeZoom = _isFit ? ComputeFitZoom() : _zoom;

                g.InterpolationMode = activeZoom > 1.01f ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = activeZoom > 1.01f ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.None;

                g.DrawImage(_image, dest);

                using (Pen borderPen = new Pen(borderColor, 1f))
                {
                    g.DrawRectangle(borderPen, dest.X, dest.Y, dest.Width, dest.Height);
                }

                if (_regions.Count > 0)
                {
                    DrawRegions(g, dest);
                }
            }

            if (_isBusy)
            {
                DrawBusyOverlay(g, bgColor, textColor, borderColor);
            }
        }

        private void DrawRegions(Graphics g, RectangleF imageRect)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Dual-contrast neutral strokes stay visible on both white and dark screenshots in any theme.
            using Pen outerBasePen = new Pen(Color.FromArgb(115, 24, 24, 24), 2f);
            using Pen innerBasePen = new Pen(Color.FromArgb(150, 220, 220, 220), 1f);
            using Pen outerActivePen = new Pen(Color.FromArgb(200, 16, 16, 16), 2.5f);
            using Pen innerActivePen = new Pen(Color.FromArgb(235, 245, 245, 245), 1.25f);
            using SolidBrush hoverBrush = new SolidBrush(Color.FromArgb(48, 128, 128, 128));
            using SolidBrush selectedBrush = new SolidBrush(Color.FromArgb(80, 110, 110, 110));
            using SolidBrush flashBrush = new SolidBrush(Color.FromArgb(125, 128, 128, 128));

            foreach (OCRTextRegion region in _regions)
            {
                PointF[] poly = MapPointsToControl(region, imageRect);
                if (poly.Length < 3) continue;

                bool isFlashed = ReferenceEquals(region, _flashedRegion);
                bool isSelected = _selectedRegions.Contains(region);
                bool isHovered = ReferenceEquals(region, _hoveredRegion);

                if (isFlashed)
                {
                    g.FillPolygon(flashBrush, poly);
                }
                else if (isSelected)
                {
                    g.FillPolygon(selectedBrush, poly);
                }
                else if (isHovered)
                {
                    g.FillPolygon(hoverBrush, poly);
                }

                if (isFlashed || isSelected || isHovered)
                {
                    g.DrawPolygon(outerActivePen, poly);
                    g.DrawPolygon(innerActivePen, poly);
                }
                else
                {
                    g.DrawPolygon(outerBasePen, poly);
                    g.DrawPolygon(innerBasePen, poly);
                }
            }
        }

        private void DrawBusyOverlay(Graphics g, Color bgColor, Color textColor, Color borderColor)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Size textSize = TextRenderer.MeasureText(_busyMessage, Font);
            int padX = 16;
            int padY = 8;
            int pillW = textSize.Width + padX * 2;
            int pillH = textSize.Height + padY * 2;
            Rectangle pill = new Rectangle((Width - pillW) / 2, 16, pillW, pillH);

            using SolidBrush pillBg = new SolidBrush(Color.FromArgb(230, bgColor));
            using Pen pillBorder = new Pen(borderColor, 1f);
            g.FillRectangle(pillBg, pill);
            g.DrawRectangle(pillBorder, pill);
            TextRenderer.DrawText(g, _busyMessage, Font, pill, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        private void StartPan(Point mouse)
        {
            _isPanning = true;
            _isFit = false;
            _panStartMouse = mouse;
            _panStartOffset = _panOffset;
            Capture = true;
            UpdateCursor();
        }

        private void ZoomAt(PointF mouse, float factor)
        {
            if (_image == null) return;

            float fitZoom = ComputeFitZoom();
            float minAllowed = Math.Min(MinManualZoom, fitZoom);
            float oldZoom = _isFit ? fitZoom : _zoom;
            float newZoom = Math.Clamp(oldZoom * factor, minAllowed, MaxZoom);
            if (Math.Abs(newZoom - oldZoom) < 0.0001f) return;

            RectangleF oldRect = GetImageRect(oldZoom);
            float imgX = (mouse.X - oldRect.X) / oldZoom;
            float imgY = (mouse.Y - oldRect.Y) / oldZoom;

            _isFit = false;
            _zoom = newZoom;

            float centerX = Width * 0.5f;
            float centerY = Height * 0.5f;
            float newWidth = _image.Width * newZoom;
            float newHeight = _image.Height * newZoom;

            float desiredLeft = mouse.X - imgX * newZoom;
            float desiredTop = mouse.Y - imgY * newZoom;

            _panOffset = new PointF(
                desiredLeft - (centerX - newWidth * 0.5f),
                desiredTop - (centerY - newHeight * 0.5f));

            Invalidate();
        }

        internal float ComputeFitZoom()
        {
            if (_image == null || _image.Width <= 0 || _image.Height <= 0) return 1f;

            float availW = Math.Max(16f, Width - ImagePadding * 2f);
            float availH = Math.Max(16f, Height - ImagePadding * 2f);
            float scale = Math.Min(availW / _image.Width, availH / _image.Height);
            return Math.Clamp(scale, MinFitZoom, MaxFitZoom);
        }

        private RectangleF GetImageRect()
        {
            float scale = _isFit ? ComputeFitZoom() : _zoom;
            return GetImageRect(scale);
        }

        private RectangleF GetImageRect(float scale)
        {
            if (_image == null) return RectangleF.Empty;
            float drawW = _image.Width * scale;
            float drawH = _image.Height * scale;
            float x = (Width - drawW) * 0.5f + (_isFit ? 0f : _panOffset.X);
            float y = (Height - drawH) * 0.5f + (_isFit ? 0f : _panOffset.Y);
            return new RectangleF(x, y, drawW, drawH);
        }

        private PointF[] MapPointsToControl(OCRTextRegion region, RectangleF imageRect)
        {
            float scale = _isFit ? ComputeFitZoom() : _zoom;
            if (region.Points != null && region.Points.Length >= 3)
            {
                PointF[] mapped = new PointF[region.Points.Length];
                for (int i = 0; i < region.Points.Length; i++)
                {
                    mapped[i] = new PointF(
                        imageRect.X + region.Points[i].X * scale,
                        imageRect.Y + region.Points[i].Y * scale);
                }
                return mapped;
            }

            RectangleF b = region.Bounds;
            return new[]
            {
                new PointF(imageRect.X + b.Left * scale, imageRect.Y + b.Top * scale),
                new PointF(imageRect.X + b.Right * scale, imageRect.Y + b.Top * scale),
                new PointF(imageRect.X + b.Right * scale, imageRect.Y + b.Bottom * scale),
                new PointF(imageRect.X + b.Left * scale, imageRect.Y + b.Bottom * scale)
            };
        }

        private OCRTextRegion HitTestRegion(Point controlPoint)
        {
            if (_image == null || _regions.Count == 0) return null;

            RectangleF rect = GetImageRect();
            float scale = _isFit ? ComputeFitZoom() : _zoom;
            if (scale <= 0f) return null;

            PointF imgPt = new PointF((controlPoint.X - rect.X) / scale, (controlPoint.Y - rect.Y) / scale);

            for (int i = _regions.Count - 1; i >= 0; i--)
            {
                OCRTextRegion r = _regions[i];
                if (r.Points != null && r.Points.Length >= 3)
                {
                    if (PointInPolygon(imgPt, r.Points)) return r;
                }
                else if (r.Bounds.Contains(imgPt))
                {
                    return r;
                }
            }

            return null;
        }

        private static bool PointInPolygon(PointF pt, PointF[] poly)
        {
            bool inside = false;
            int j = poly.Length - 1;
            for (int i = 0; i < poly.Length; i++)
            {
                if (((poly[i].Y > pt.Y) != (poly[j].Y > pt.Y)) &&
                    (pt.X < (poly[j].X - poly[i].X) * (pt.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-6f) + poly[i].X))
                {
                    inside = !inside;
                }
                j = i;
            }
            return inside;
        }

        private void UpdateCursor()
        {
            if (_isPanning || _spaceHeld)
            {
                Cursor = Cursors.SizeAll;
            }
            else if (_hoveredRegion != null)
            {
                Cursor = Cursors.Hand;
            }
            else
            {
                Cursor = Cursors.Default;
            }
        }

        private void UpdateToolTip(OCRTextRegion region)
        {
            string next = region?.Text;
            if (string.IsNullOrEmpty(next))
            {
                ClearToolTip();
                return;
            }

            if (next.Length > 160)
            {
                next = next.Substring(0, 160) + "...";
            }

            if (!string.Equals(_lastToolTipText, next, StringComparison.Ordinal))
            {
                _lastToolTipText = next;
                _toolTip.SetToolTip(this, next);
            }
        }

        private void ClearToolTip()
        {
            if (_lastToolTipText != null)
            {
                _lastToolTipText = null;
                _toolTip.SetToolTip(this, "");
            }
        }
    }
}
