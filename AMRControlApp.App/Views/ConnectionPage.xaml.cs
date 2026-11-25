using KionController.App.ViewModels;

namespace KionController.App.Views;

public partial class ConnectionPage : ContentPage
{
    public ConnectionPage(ConnectionViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
