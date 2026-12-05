using System.Windows;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private bool _beltBusy;
    private async void RunBelt(object sender, RoutedEventArgs e) => await SendBeltAsync(true);
    private async void StopBelt(object sender, RoutedEventArgs e) => await SendBeltAsync(false);

    private async Task SendBeltAsync(bool running)
    {
        if (_beltBusy || !_connected || _view is not { } view || _station is not { } station || !IsValidHeader(Token)) return;
        if (!running) station.CancelPalletExchange();
        if (running && (ExchangeActive || ExchangePending || !station.CanOperateEquipment || _autoArmed || _operation is not null)) return;
        station.Cam2.PlacementTrace.Reset();
        if (!running) StopArmed("벨트 정지 요청 · 자동 운전과 후속 로봇 명령 중단");
        _beltBusy = true;
        BeltStatus.Text = running ? "벨트 구동 명령 전송 중" : "벨트 정지 명령 전송 중";
        RefreshActions();
        try
        {
            await station.PalletArm.SetBeltAsync(running, Token, view.Token);
            if (_view != view) return;
            BeltStatus.Text = running ? "벨트 구동 응답 확인" : "벨트 정지 응답 확인";
            RecordEvent(BeltStatus.Text);
        }
        catch (OperationCanceledException) when (view.IsCancellationRequested) { }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (_view != view) return;
            BeltStatus.Text = "벨트 상태 미확인 · " + ConnectionError(ex);
            RecordEvent(BeltStatus.Text);
            if (ex is not System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest })
                UpdateConnection(FeedState.Offline, ConnectionError(ex));
        }
        finally { _beltBusy = false; if (_view is not null) RefreshActions(); }
    }
}
