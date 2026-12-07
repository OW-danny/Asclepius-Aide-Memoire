namespace Asclepius.app
{
    public partial class MainPage : ContentPage
    {
        public MainPage()
        {
            InitializeComponent();

            blazorWebView.RootComponents.Add(
                new Microsoft.AspNetCore.Components.WebView.Maui.RootComponent
                {
                    Selector = "#app",
                    ComponentType = typeof(Components.Routes)
                });
        }
    }
}
