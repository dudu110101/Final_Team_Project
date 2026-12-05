using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace VisionCell.Wpf;

// 중앙 서버 V5의 CAM2 검사 사진 수신 API. 로그인한 작업자 세션을 그대로 사용합니다.
internal sealed partial class CentralServerClient
{
    internal async Task<HttpStatusCode> UploadCam2PhotoAsync(string deviceId, string imageId, string kind, string? productId,
        string? sideEventId, byte[] image, CancellationToken cancellation)
    {
        string route = $"cam2/images?image_id={Uri.EscapeDataString(imageId)}&device_id={Uri.EscapeDataString(deviceId)}&kind={kind}" +
            (productId is null ? "" : "&product_id=" + Uri.EscapeDataString(productId)) +
            (sideEventId is null ? "" : "&side_event_id=" + Uri.EscapeDataString(sideEventId));
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(image);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", imageId + ".png");
        using var response = await _http.PostAsync(route, form, cancellation).ConfigureAwait(false);
        return response.StatusCode;
    }
}
