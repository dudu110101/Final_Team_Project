using System.Globalization;
using System.IO;
using System.Net.Http;

namespace VisionCell.Wpf.PalletArm;

internal sealed class PalletArmClient(HttpClient http) : IDisposable
{
    internal static readonly Uri Endpoint = new("http://192.168.1.10:8765/arm");
    private const int AxisCount = 6;
    private const int StepUs = 15;
    private const int CommandDelayMs = 35;
    private const int GroupSettleMs = 500;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private long _validReplies;
    internal long ValidReplies => Interlocked.Read(ref _validReplies);

    public PalletArmClient() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(4),
        MaxResponseContentBufferSize = 4096
    }) { }

    public async Task<int[]> CheckAsync(string token, CancellationToken cancellation)
    {
        await _commands.WaitAsync(cancellation).ConfigureAwait(false);
        try { return await SendAsync("POSE", token, cancellation).ConfigureAwait(false); }
        finally { _commands.Release(); }
    }

    public async Task<int[]> MoveAsync(PalletPoseFile poses, int? slot, string token, CancellationToken cancellation, Action<string>? progress = null, bool pickupCheck = false)
    {
        await _commands.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            int[] current = await SendAsync("POSE", token, cancellation).ConfigureAwait(false);
            var stages = pickupCheck ? poses.PickupCheck()
                : slot is int number ? poses.Placement(number, current[5]) : poses.Pickup();
            var plan = stages.Select(item => (item.Stage, item.Target, Groups: poses.AxisGroups(item.Key))).ToArray();
            foreach (var (stage, target, groups) in plan)
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Invoke(stage + " · 명령 시작");
                progress?.Invoke(stage + " · 축 순서 " + string.Join(" → ", Enumerable.Range(1, 6)
                    .Where(group => groups.Contains(group)).Select(group =>
                        string.Join(",", Enumerable.Range(1, 6).Where(axis => groups[axis - 1] == group)))));
                for (int group = 1; group <= 6; group++)
                {
                    var axes = Enumerable.Range(0, 6).Where(axis => groups[axis] == group).ToArray();
                    if (axes.Length == 0) continue;
                    var origin = current;
                    int steps = (axes.Max(axis => Math.Abs(target[axis] - origin[axis])) + StepUs - 1) / StepUs;
                    for (int step = 1; step <= steps; step++)
                    {
                        var next = (int[])origin.Clone();
                        foreach (int axis in axes)
                            next[axis] += (int)Math.Round((target[axis] - origin[axis]) * (double)step / steps);
                        string command = "SET " + string.Join(" ", next.Select(value => value.ToString(CultureInfo.InvariantCulture)));
                        current = await SendAsync(command, token, cancellation).ConfigureAwait(false);
                        if (!current.SequenceEqual(next))
                            throw new InvalidDataException("Mega가 요청과 다른 관절값을 반환했습니다.");
                        await Task.Delay(CommandDelayMs, cancellation).ConfigureAwait(false);
                    }
                    if (steps > 0) await Task.Delay(GroupSettleMs, cancellation).ConfigureAwait(false);
                }
                progress?.Invoke(stage + " · 목표 명령값 응답 확인");
            }
            return current;
        }
        finally { _commands.Release(); }
    }

    public async Task<bool> ReadPickupSensorAsync(string token, CancellationToken cancellation)
    {
        await _commands.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            bool detected = (await SendTextAsync("SENSOR", token, cancellation).ConfigureAwait(false)).Trim() switch
            {
                "SENSOR LOW" => true,
                "SENSOR HIGH" => false,
                _ => throw new InvalidDataException("Mega의 D22 센서 응답이 올바르지 않습니다.")
            };
            Interlocked.Increment(ref _validReplies);
            return detected;
        }
        finally { _commands.Release(); }
    }

    public async Task SetBeltAsync(bool running, string token, CancellationToken cancellation)
    {
        await _commands.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string command = running ? "RUN" : "STOP";
            string reply = (await SendTextAsync(command, token, cancellation).ConfigureAwait(false)).Trim();
            if (reply != "OK BELT " + command)
                throw new InvalidDataException("벨트 명령 응답이 맞지 않습니다. Mega와 라파 중계를 확인하세요.");
            Interlocked.Increment(ref _validReplies);
        }
        finally { _commands.Release(); }
    }

    public async Task ActivateAsync(string token, CancellationToken cancellation)
    {
        await _commands.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            for (int axis = 1; axis <= AxisCount; axis++)
            {
                string reply = await SendTextAsync(axis.ToString(CultureInfo.InvariantCulture), token, cancellation).ConfigureAwait(false);
                if (!reply.StartsWith($"CH {axis} D{axis + 1} HOLD ", StringComparison.Ordinal))
                    throw new InvalidDataException($"{axis}번 축 활성화 응답을 확인하지 못했습니다.");
                Interlocked.Increment(ref _validReplies);
                await Task.Delay(600, cancellation).ConfigureAwait(false);
            }
        }
        finally { _commands.Release(); }
    }

    private async Task<string> SendTextAsync(string command, string token, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(command)
        };
        request.Headers.Add("X-Arm-Token", token);
        using var response = await http.SendAsync(request, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string detail = (int)response.StatusCode switch
            {
                403 => "라즈베리파이 연결 토큰을 확인하세요.",
                400 when command is "RUN" or "STOP" => "라파 중계가 벨트 명령을 허용하지 않습니다. 동봉한 CAM3 중계 파일을 적용하세요.",
                502 => "라즈베리파이에 연결됐지만 Mega 응답을 받지 못했습니다.",
                int status => $"라즈베리파이 중계 응답 오류 (HTTP {status})"
            };
            throw new HttpRequestException(detail, null, response.StatusCode);
        }

        return await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
    }

    private async Task<int[]> SendAsync(string command, string token, CancellationToken cancellation)
    {
        string reply = await SendTextAsync(command, token, cancellation).ConfigureAwait(false);
        var fields = reply.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int[] values = new int[6];
        if (fields.Length != 7 || fields[0] != "POSE")
            throw new InvalidDataException("Mega의 6축 POSE 응답 형식이 올바르지 않습니다.");
        for (int axis = 0; axis < values.Length; axis++)
            if (!int.TryParse(fields[axis + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[axis]))
                throw new InvalidDataException("Mega의 POSE 응답에 숫자가 아닌 관절값이 있습니다.");
        if (!PalletPoseFile.IsValid(values))
            throw new InvalidDataException("Mega의 POSE 응답에 허용 범위를 벗어난 관절값이 있습니다.");
        Interlocked.Increment(ref _validReplies);
        return values;
    }

    public void Dispose() => http.Dispose();
}
