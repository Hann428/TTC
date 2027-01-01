using System.Windows;

namespace CheatL.Desktop;

public partial class MainWindow
{
    void CompleteView_Click(object sender, RoutedEventArgs e)
    {
        if (numericTrainer != null)
        {
            Tell("当前为通用变化扫描。引擎识别后可在这里打开所有识别属性。");
            return;
        }
        OpenTrainer(activate: false);
        if (trainer is not { } quick) return;
        if (quick.IsLoaded)
        {
            quick.OpenFullAttributes();
            return;
        }
        // WPF may finish loading the quick panel after its first Show returns.
        quick.Loaded += OpenWhenReady;
        void OpenWhenReady(object source, RoutedEventArgs args)
        {
            quick.Loaded -= OpenWhenReady;
            if (!closing && ReferenceEquals(trainer, quick))
                quick.OpenFullAttributes();
        }
    }
}
