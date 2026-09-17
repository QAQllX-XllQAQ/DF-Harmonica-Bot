using System;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 数值输入框的小助手：<c>local:NumericBox.Enable="True"</c>
    ///
    ///  * 获得焦点时自动全选 —— 直接打字就是替换，不会变成「45 + 60 = 4560」这种越界值；
    ///  * 只接受数字与正负号，字母/汉字直接挡掉（免得绑定的 int 转换失败留下红框）；
    ///  * 中文输入法的全角数字（１２３）自动转成半角；
    ///  * 粘贴进来的内容同样过滤。
    /// </summary>
    public static class NumericBox
    {
        public static readonly DependencyProperty EnableProperty = DependencyProperty.RegisterAttached(
            "Enable", typeof(bool), typeof(NumericBox), new PropertyMetadata(false, OnEnableChanged));

        public static void SetEnable(DependencyObject element, bool value)
        {
            element.SetValue(EnableProperty, value);
        }

        public static bool GetEnable(DependencyObject element)
        {
            return (bool)element.GetValue(EnableProperty);
        }

        private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = d as TextBox;
            if (box == null)
                return;

            if ((bool)e.NewValue)
            {
                box.GotKeyboardFocus += OnGotKeyboardFocus;
                box.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
                box.PreviewTextInput += OnPreviewTextInput;
                DataObject.AddPastingHandler(box, OnPaste);
            }
            else
            {
                box.GotKeyboardFocus -= OnGotKeyboardFocus;
                box.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
                box.PreviewTextInput -= OnPreviewTextInput;
                DataObject.RemovePastingHandler(box, OnPaste);
            }
        }

        private static void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null)
                return;

            // 键盘/程序化聚焦：等输入系统把插入符安置好之后再全选，
            // 否则随后的插入符定位会把选区清掉。
            box.SelectAll();
            box.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (box.IsKeyboardFocusWithin && box.SelectionLength == 0)
                {
                    box.SelectAll();
                    box.CaretIndex = box.Text.Length;
                }
            }), DispatcherPriority.Input);
        }

        /// <summary>鼠标点进来时先全选再交出焦点，避免「点一下就把插入符放到中间」。</summary>
        private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null || box.IsKeyboardFocusWithin)
                return;

            e.Handled = true;
            box.Focus();
            box.SelectAll();
        }

        private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null)
                return;

            var normalized = Normalize(e.Text);
            if (normalized.Length == 0)
            {
                e.Handled = true;      // 非同数字字符：直接丢弃
                return;
            }

            if (normalized == e.Text)
                return;

            // 全角数字等：自己插入半角版本
            e.Handled = true;
            box.SelectedText = normalized;
            box.CaretIndex += normalized.Length;
        }

        private static void OnPaste(object sender, DataObjectPastingEventArgs e)
        {
            var text = e.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
            var normalized = Normalize(text);

            if (normalized.Length == 0)
            {
                e.CancelCommand();
                return;
            }

            if (normalized == text)
                return;

            e.CancelCommand();
            var box = sender as TextBox;
            if (box != null)
                box.SelectedText = normalized;
        }

        /// <summary>去掉空白、把全角数字/符号转成半角，并丢弃其它字符。</summary>
        public static string Normalize(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "";

            var builder = new StringBuilder(input.Length);
            foreach (var ch in input.Trim())
            {
                if (ch >= '0' && ch <= '9')
                    builder.Append(ch);
                else if (ch >= '０' && ch <= '９')          // 全角数字
                    builder.Append((char)('0' + (ch - '０')));
                else if (ch == '-' || ch == '－')
                    builder.Append('-');
                else if (ch == '+' || ch == '＋')
                    builder.Append('+');
            }

            return builder.ToString();
        }
    }
}
