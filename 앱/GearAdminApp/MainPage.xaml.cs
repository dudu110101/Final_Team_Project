namespace GearAdminApp;

public partial class MainPage : ContentPage
{
	// The server PC's Wi-Fi address (DHCP, can change). Change it in the app: menu > 서버 주소.
	const string DefaultServerUrl = "http://192.168.1.18:8001";
	const string ServerUrlKey = "ServerUrl";

	static string ServerUrl => Preferences.Get(ServerUrlKey, DefaultServerUrl);

	public MainPage()
	{
		InitializeComponent();
		LoadServer();
	}

	void LoadServer()
	{
		ErrorPanel.IsVisible = false;
		Loading.IsVisible = true;
		Loading.IsRunning = true;
		CurrentUrlLabel.Text = ServerUrl;
		Web.Source = ServerUrl + "/admin/";
	}

	void OnNavigating(object? sender, WebNavigatingEventArgs e)
	{
		Loading.IsVisible = true;
		Loading.IsRunning = true;
	}

	void OnNavigated(object? sender, WebNavigatedEventArgs e)
	{
		Loading.IsRunning = false;
		Loading.IsVisible = false;
		// Success means the server answered. A page that never loads (wrong Wi-Fi, server off) is Failure/Timeout.
		ErrorPanel.IsVisible = e.Result != WebNavigationResult.Success;
	}

	void OnRetry(object? sender, EventArgs e) => LoadServer();

	async void OnChangeAddress(object? sender, EventArgs e)
	{
		string? input = await DisplayPromptAsync(
			"서버 주소",
			"서버 PC의 주소를 입력하세요.\n예: http://192.168.1.18:8001",
			accept: "저장",
			cancel: "취소",
			initialValue: ServerUrl,
			keyboard: Keyboard.Url);

		if (input is null)
			return;

		string? normalized = NormalizeUrl(input);
		if (normalized is null)
		{
			await DisplayAlertAsync("주소 오류", "현장 서버의 사설 IP 주소 또는 HTTPS 주소를 입력하세요.\n예: http://192.168.1.18:8001", "확인");
			return;
		}

		Preferences.Set(ServerUrlKey, normalized);
		LoadServer();
	}

	static string? NormalizeUrl(string text)
	{
		text = text.Trim();
		if (text.Length == 0)
			return null;
		if (!text.Contains("://"))
			text = "http://" + text;
		if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
			return null;
		if (uri.UserInfo.Length != 0 ||
			(uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !IsPrivateIPv4(uri.Host))))
			return null;
		return uri.GetLeftPart(UriPartial.Authority);
	}

	static bool IsPrivateIPv4(string host)
	{
		if (!System.Net.IPAddress.TryParse(host, out var address) ||
			address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
			return false;
		var bytes = address.GetAddressBytes();
		return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
			(bytes[0] == 192 && bytes[1] == 168);
	}

	// Android back button: go back inside the web page before leaving the app.
	protected override bool OnBackButtonPressed()
	{
		if (!ErrorPanel.IsVisible && Web.CanGoBack)
		{
			Web.GoBack();
			return true;
		}
		return base.OnBackButtonPressed();
	}
}
