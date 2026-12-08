namespace NewHis.SharedKernel.Contracts;

public sealed record ActionCapability(
    IReadOnlyList<string> AllowedActions,
    IReadOnlyDictionary<string, string> DisabledReasons);

public sealed record CurrentActor(
    long UserId,
    long? StaffId,
    string Username,
    string DisplayName,
    long? DeptId,
    long? WardId,
    IReadOnlyList<string> Roles);
