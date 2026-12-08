using System.Text.Json;

namespace NewHis.SharedKernel.Integration;

public sealed record YbCallResult(
    string MsgId,
    bool Success,
    bool IsTimeout,
    string InfCode,
    string? ErrMsg,
    string ResponseJson,
    JsonElement? Output);

public interface IYbGatewayClient
{
    Task<string> EnsureSignedInAsync(long staffId, string opterNo, string opterName, CancellationToken ct);

    Task SignOutAsync(long staffId, string opterNo, string opterName, CancellationToken ct);

    Task<YbCallResult> CallTransactionAsync(
        string infno,
        long staffId,
        string opterNo,
        string opterName,
        object inputPayload,
        long? patientId = null,
        long? settlementId = null,
        string? insuplcAdmdvs = null,
        CancellationToken ct = default);
}
