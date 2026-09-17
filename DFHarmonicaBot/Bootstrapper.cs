using System.Windows;
using Caliburn.Micro;
using DFHarmonicaBot.ViewModels;

namespace DFHarmonicaBot
{
    public class Bootstrapper : BootstrapperBase
    {
        public Bootstrapper()
        {
            Initialize();
        }

        protected override void OnStartup(object sender, StartupEventArgs e)
        {
            // 命令行模式（自测/演练）由 App 处理，这里只在正常启动时开界面
            if (App.CommandLineMode)
                return;

            DisplayRootViewFor<MainViewModel>();
        }
    }
}
