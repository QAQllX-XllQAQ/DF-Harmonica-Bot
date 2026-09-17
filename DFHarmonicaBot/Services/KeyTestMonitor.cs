using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Threading;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 键位自测：直接读系统的按键状态，把「现在按住的键 + 按住哪个鼠标键」翻译成口琴音。
    /// 不依赖游戏，用来验证按键映射与输入注入是否正常。
    /// </summary>
    public sealed class KeyTestMonitor : IDisposable
    {
        private readonly DispatcherTimer _timer;
        private readonly Func<bool> _invertOctaveButtons;
        private string _lastText = "";

        public KeyTestMonitor(Func<bool> invertOctaveButtons)
        {
            _invertOctaveButtons = invertOctaveButtons;
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (s, e) => Poll();
        }

        public event Action<string> Updated;

        public void Start()
        {
            _timer.Start();
        }

        public void Stop()
        {
            _timer.Stop();
        }

        private void Poll()
        {
            var text = Describe();
            if (text == _lastText)
                return;

            _lastText = text;
            var handler = Updated;
            if (handler != null)
                handler(text);
        }

        private string Describe()
        {
            var invert = _invertOctaveButtons();
            var modifiers = NativeInput.ObserveModifiers(invert);

            var heldKeys = new List<HarmonicaKey>();
            foreach (var key in HarmonicaKeyMap.Keys)
            {
                if (NativeInput.IsKeyDown(key))
                    heldKeys.Add(key);
            }

            var buttons = new List<string>();
            if ((modifiers & HarmonicaModifier.Low) != 0) buttons.Add("左键");
            if ((modifiers & HarmonicaModifier.High) != 0) buttons.Add("右键");
            if ((modifiers & HarmonicaModifier.Sharp) != 0) buttons.Add("中键");

            var sb = new StringBuilder();
            sb.Append("按住：");
            if (buttons.Count == 0 && heldKeys.Count == 0)
            {
                sb.Append("（无）");
                return sb.ToString();
            }

            if (buttons.Count > 0)
                sb.Append(string.Join("+", buttons));
            else
                sb.Append("无修饰");

            sb.Append("  |  ");

            if (heldKeys.Count == 0)
            {
                sb.Append("未按音位键");
                return sb.ToString();
            }

            var names = new List<string>();
            foreach (var key in heldKeys)
                names.Add(HarmonicaKeyMap.KeyLabel(key));
            sb.Append("音位键 " + string.Join(" ", names));

            if (heldKeys.Count == 1)
            {
                var offset = OffsetOf(heldKeys[0], modifiers);
                sb.Append(string.Format(CultureInfo.InvariantCulture, "  →  {0}（偏移 {1}）",
                    HarmonicaKeyMap.SolfegeName(offset), offset));
            }
            else
            {
                sb.Append("  →  多个音位键同时按下（游戏里通常只认后按的那个）");
            }

            return sb.ToString();
        }

        private static int OffsetOf(HarmonicaKey key, HarmonicaModifier modifiers)
        {
            var index = Array.IndexOf(HarmonicaKeyMap.Keys, key);
            var offset = HarmonicaKeyMap.KeyOffsets[index];

            if ((modifiers & HarmonicaModifier.Low) != 0) offset -= 12;
            if ((modifiers & HarmonicaModifier.High) != 0) offset += 12;
            if ((modifiers & HarmonicaModifier.Sharp) != 0) offset += 1;
            return offset;
        }

        public void Dispose()
        {
            _timer.Stop();
        }
    }
}
