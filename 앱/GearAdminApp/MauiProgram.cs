#if ANDROID
using Microsoft.Maui.Handlers;
#endif

namespace GearAdminApp;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder.UseMauiApp<App>();

#if ANDROID
		// The admin page keeps its login token in localStorage, so the WebView needs DOM storage + JavaScript.
		WebViewHandler.Mapper.AppendToMapping("GearWebSettings", (handler, view) =>
		{
			handler.PlatformView.Settings.JavaScriptEnabled = true;
			handler.PlatformView.Settings.DomStorageEnabled = true;
		});
#endif

		return builder.Build();
	}
}
