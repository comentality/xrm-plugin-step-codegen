using System;
using System.Drawing;
using System.Windows.Forms;

namespace PluginStepCodegen
{
    /// <summary>
    /// Tooltips for the cell under the pointer, not the whole row. A ListView's own tips belong
    /// to the row, so a row whose cells say different things had to say all of it wherever it
    /// was hovered, including the text already in plain sight beside the pointer.
    ///
    /// What a cell says comes from its sub-item's <see cref="ListViewItem.ListViewSubItem.Tag"/>:
    /// a <c>Func&lt;bool, string&gt;</c> is asked, and told whether the cell's text is cut short;
    /// a string is shown as it is. With neither, the first cell falls back to the row's
    /// <see cref="ListViewItem.ToolTipText"/>. A string or fallback note leads with the cell's
    /// whole text when that is cut short, and does not repeat it when it fits.
    ///
    /// The tip is timed and shown here rather than left to a ToolTip bound to the control. A
    /// bound ToolTip treats the whole list as one tool: changing its text from cell to cell
    /// restarted or swallowed the pop-up, and it showed nothing at all while XrmToolBox was not
    /// the active window.
    /// </summary>
    public sealed class CellTips
    {
        /// <summary>How long the pointer rests on a cell before its tip shows.</summary>
        internal const int RestMs = 250;

        /// <summary>From one tip straight to the next cell's, the wait is all but gone.</summary>
        private const int ReshowMs = 40;

        /// <summary>How far below the pointer a tip starts: just under it, where Windows puts its own.</summary>
        internal static int Drop
        {
            get { return SystemInformation.CursorSize.Height * 2 / 3; }
        }

        private readonly ListView _list;
        private readonly ToolTip _tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
        private readonly Timer _rest = new Timer();
        private ListViewItem _item;
        private int _column = -1;
        private bool _showing;

        /// <summary>
        /// A tip has been put in front of somebody: the row, and which of its cells. What a list
        /// uses to know a row's note has been read, such as the one saying it is new.
        /// </summary>
        public event Action<ListViewItem, int> Shown;

        public CellTips(ListView list)
        {
            _list = list;
            list.ShowItemToolTips = false;
            list.MouseMove += (s, e) => Track(e.Location);
            list.MouseLeave += (s, e) => Forget();
            // A click or a scroll is the pointer's business elsewhere; the tip comes back when
            // it moves to another cell.
            list.MouseDown += (s, e) => Hide();
            list.MouseWheel += (s, e) => Hide();
            list.Disposed += (s, e) =>
            {
                _rest.Dispose();
                _tip.Dispose();
            };
            _rest.Tick += (s, e) => Show();
        }

        private void Track(Point at)
        {
            var hit = _list.HitTest(at);
            var item = hit.Item;
            var column = item == null || hit.SubItem == null ? -1 : item.SubItems.IndexOf(hit.SubItem);
            if (item == _item && column == _column)
            {
                return;
            }

            var wasShowing = _showing;
            Hide();
            _item = item;
            _column = column;
            if (column >= 0)
            {
                _rest.Interval = wasShowing ? ReshowMs : RestMs;
                _rest.Start();
            }
        }

        private void Show()
        {
            _rest.Stop();
            if (_item == null || _item.ListView != _list || _column < 0 || _column >= _item.SubItems.Count
                || _list.IsDisposed || !_list.IsHandleCreated)
            {
                return;
            }

            var at = _list.PointToClient(Cursor.Position);
            if (!_list.ClientRectangle.Contains(at))
            {
                return;
            }

            var text = TextFor(_item, _column);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _tip.Show(text, _list, at.X, at.Y + Drop, 30000);
            _showing = true;

            var shown = Shown;
            if (shown != null)
            {
                shown(_item, _column);
            }
        }

        private void Hide()
        {
            _rest.Stop();
            if (_showing)
            {
                _tip.Hide(_list);
                _showing = false;
            }
        }

        private void Forget()
        {
            Hide();
            _item = null;
            _column = -1;
        }

        private string TextFor(ListViewItem item, int column)
        {
            var cell = item.SubItems[column];
            var compose = cell.Tag as Func<bool, string>;
            if (compose != null)
            {
                return compose(CutShort(item, column));
            }

            var note = cell.Tag as string ?? (column == 0 ? item.ToolTipText : null);
            var text = cell.Text.Trim();
            if (text.Length == 0 || !CutShort(item, column) || (note != null && note.Contains(text)))
            {
                return note;
            }

            return string.IsNullOrEmpty(note) ? text : text + "\r\n" + note;
        }

        /// <summary>
        /// Whether the cell's text is wider than the room it is drawn in. The margins are what
        /// the control's own column sizing leaves around a text that just fits, measured at 96
        /// DPI: the first cell's label rectangle is a pixel narrower than its text, and the other
        /// cells keep five pixels between them for padding.
        /// </summary>
        private static bool CutShort(ListViewItem item, int column)
        {
            var cell = item.SubItems[column];
            var width = TextRenderer.MeasureText(cell.Text, cell.Font ?? item.Font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            return column == 0
                ? width > item.GetBounds(ItemBoundsPortion.Label).Width + 1
                : width > cell.Bounds.Width - 5;
        }
    }
}
