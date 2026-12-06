using System.Windows;
namespace Blackframe
{
    public partial class App : Application
    {
        public App()
        {
            DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.Message, "BLACKFRAME", MessageBoxButton.OK, MessageBoxImage.Warning);
                e.Handled = true;
            };
        }
    }
}
