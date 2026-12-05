using System.Drawing;
using System.Windows.Forms;

namespace PluginStepCodegen
{
    /// <summary>
    /// Tooltips for the cell under the pointer, not the whole row. A ListView's own tips belong
    /// to the row, so a row whose cells say different things had to say all of it wherever it
    /// was hovered, including the text already in plain sight beside the pointer.
    ///
    /// The first cell shows the row's <see cref="ListViewItem.ToolTipText"/>; any other cell
    /// shows its sub-item's <see cref="ListViewItem.ListViewSubItem.Tag"/> when that is a string.
    /// A cell cut short with an ellipsis leads with its whole text; one that fits does not
    /// repeat it.
    /// </summary>
    public sealed class CellTips
    {
        private readonly ListView _list;
        private readonly ToolTip _tip = new ToolTip { AutoPopDelay = 30000 };
        private ListViewItem _item;
        private int _column = -1;

        public CellTips(ListView list)
        {
            _list = list;
            list.ShowItemToolTips = false;
            list.MouseMove += (s, e) => Track(e.Location);
            list.MouseLeave += (s, e) => Forget();
            list.Disposed += (s, e) => _tip.Dispose();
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

            _item = item;
            _column = column;
            var text = column < 0 ? null : TextFor(item, column);
            _tip.SetToolTip(_list, string.IsNullOrEmpty(text) ? null : text);
        }

        private void Forget()
        {
            _item = null;
            _column = -1;
            _tip.SetToolTip(_list, null);
        }

        private string TextFor(ListViewItem item, int column)
        {
            var cell = item.SubItems[column];
            var note = column == 0 ? item.ToolTipText : cell.Tag as string;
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
        private bool CutShort(ListViewItem item, int column)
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
