using System.Windows.Controls;
using System.Windows.Threading;

namespace XboxArtSync.Gui.Views;

public partial class DialogView : UserControl
{
    public DialogView()
    {
        InitializeComponent();
        // Move focus into the dialog each time a new one appears, so Enter confirms it.
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not null)
                Dispatcher.BeginInvoke(() => Primary.Focus(), DispatcherPriority.Input);
        };
    }
}
