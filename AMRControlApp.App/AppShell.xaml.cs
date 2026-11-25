using KionController.App.Views;

namespace KionController.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("controller", typeof(ControllerPage));
    }
}
