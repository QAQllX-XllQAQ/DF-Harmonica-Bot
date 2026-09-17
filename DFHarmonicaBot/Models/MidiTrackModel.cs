using System.Globalization;
using DFHarmonicaBot.Services;

namespace DFHarmonicaBot.Models
{
    /// <summary>音轨列表里的一项（对应一个 TrackChunk）。</summary>
    public class MidiTrackModel
    {
        private bool _isChecked;

        public TrackInfo Info { get; private set; }

        public string TrackName
        {
            get
            {
                var name = string.IsNullOrEmpty(Info.Name) ? "（未命名音轨）" : Info.Name;
                return string.Format(CultureInfo.InvariantCulture, "{0}　[{1} 个音]", name, Info.NoteCount);
            }
        }

        public int NoteCount
        {
            get { return Info.NoteCount; }
        }

        public bool HasNotes
        {
            get { return Info.NoteCount > 0; }
        }

        public bool IsChecked
        {
            get { return _isChecked; }
            set
            {
                _isChecked = value;
                var handler = CheckedChanged;
                if (handler != null)
                    handler();
            }
        }

        /// <summary>勾选发生变化（界面据此重排曲目）。</summary>
        public event System.Action CheckedChanged;

        public MidiTrackModel(TrackInfo info, bool isChecked)
        {
            Info = info;
            _isChecked = isChecked;
        }
    }
}
