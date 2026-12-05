using System;
using System.Drawing;
using System.Windows.Forms;

namespace PluginStepCodegen
{
    /// <summary>
    /// The <see cref="CellTips"/> behaviour for a single control: the same short rest, shown
    /// under the pointer by hand, and shown while XrmToolBox is not the active window. The text
    /// is asked for when the tip is about to show, so it is never older than the control.
    /// </summary>
    public sealed class ControlTip
    {
        private readonly Control _control;
        private readonly Func<string> _text;
        private readonly ToolTip _tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
        private readonly Timer _rest = new Timer { Interval = CellTips.RestMs };
        private bool _showing;

        public ControlTip(Control control, Func<string> text)
        {
            _control = control;
            _text = text;
            control.MouseEnter += (s, e) => _rest.Start();
            control.MouseLeave += (s, e) => Hide();
            control.MouseDown += (s, e) => Hide();
            control.Disposed += (s, e) =>
            {
                _rest.Dispose();
                _tip.Dispose();
            };
            _rest.Tick += (s, e) => Show();
        }

        private void Show()
        {
            _rest.Stop();
            if (_control.IsDisposed || !_control.IsHandleCreated)
            {
                return;
            }

            var at = _control.PointToClient(Cursor.Position);
            if (!_control.ClientRectangle.Contains(at))
            {
                return;
            }

            var text = _text();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _tip.Show(text, _control, at.X, at.Y + CellTips.Drop, 30000);
            _showing = true;
        }

        private void Hide()
        {
            _rest.Stop();
            if (_showing)
            {
                _tip.Hide(_control);
                _showing = false;
            }
        }
    }

    /// <summary>
    /// A one-line status label that ends in an ellipsis when it runs out of room and says
    /// whether it did. A stock Label with AutoEllipsis pops its own tooltip of the whole text
    /// the moment the pointer arrives, which would sit on top of a <see cref="ControlTip"/>; this
    /// one draws the ellipsis itself and leaves the tip to whoever attached one.
    /// </summary>
    public class StatusLabel : Label
    {
        private const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

        public StatusLabel()
        {
            AutoEllipsis = false;
        }

        /// <summary>Whether the text is wider than the label, and so ends in an ellipsis.</summary>
        public bool CutShort
        {
            get
            {
                return TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue),
                    Flags & ~TextFormatFlags.EndEllipsis).Width > ClientSize.Width;
            }
        }

        private string _lead;

        /// <summary>
        /// The start of the text to draw in <see cref="LeadColor"/> - "1 new" - or null. Only used
        /// while the text really starts with it.
        /// </summary>
        public string Lead
        {
            get { return _lead; }
            set
            {
                if (_lead != value)
                {
                    _lead = value;
                    Invalidate();
                }
            }
        }

        public Color LeadColor { get; set; } = Color.SeaGreen;

        /// <summary>
        /// Where the lead ends, in client coordinates, or 0 when there is none to colour. Measured
        /// through the space after it, so the boundary falls between glyphs.
        /// </summary>
        public int LeadRight(IDeviceContext dc)
        {
            if (string.IsNullOrEmpty(_lead) || !Enabled || !Text.StartsWith(_lead, StringComparison.Ordinal))
            {
                return 0;
            }

            var unbounded = new Size(int.MaxValue, int.MaxValue);
            var measure = Flags & ~TextFormatFlags.EndEllipsis;
            var padded = TextRenderer.MeasureText(dc, _lead, Font, unbounded, measure).Width;
            var bare = TextRenderer.MeasureText(dc, _lead, Font, unbounded, measure | TextFormatFlags.NoPadding).Width;
            var withSpace = TextRenderer.MeasureText(dc, _lead + " ", Font, unbounded, measure | TextFormatFlags.NoPadding).Width;
            return Math.Min(ClientSize.Width, (padded - bare) / 2 + withSpace);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var colour = Enabled ? ForeColor : SystemColors.GrayText;
            var split = LeadRight(e.Graphics);
            if (split <= 0)
            {
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, colour, Flags);
                return;
            }

            // The whole line twice, each through its own clip, so the glyphs land exactly where
            // one plain draw would put them and the ellipsis still works on the rest. TextRenderer
            // ignores a Graphics clip unless told to keep it.
            var clipped = Flags | TextFormatFlags.PreserveGraphicsClipping;
            var state = e.Graphics.Save();
            e.Graphics.SetClip(new Rectangle(0, 0, split, Height));
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, LeadColor, clipped);
            e.Graphics.Restore(state);
            state = e.Graphics.Save();
            e.Graphics.SetClip(new Rectangle(split, 0, Math.Max(0, Width - split), Height));
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, colour, clipped);
            e.Graphics.Restore(state);
        }
    }
}
