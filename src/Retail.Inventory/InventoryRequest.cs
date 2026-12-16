using System.Globalization;
using System.Security.Claims;
using Grpc.Core;

namespace Retail.Inventory;

internal static class InventoryRequest
{
    public static ReferenceIdentity Identity(string id, string name, string system, string source) =>
        new(RequiredId(id, "id"), Text(name, "name", 200), Text(system, "source_system", 80), Text(source, "source_id", 160));

    public static Guid Actor(ServerCallContext context) =>
        Guid.Parse(context.GetHttpContext().User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static Guid RequirePinRegister(Guid register, ServerCallContext context)
    {
        var user = context.GetHttpContext().User;
        if (user.HasClaim(IRegisterReceiptAuthority.PinClaim, "true") &&
            (!Guid.TryParseExact(user.FindFirstValue(IRegisterReceiptAuthority.RegisterClaim), "D", out var bound) || bound != register))
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The PIN session belongs to another register."));
        return register;
    }

    public static Guid? OptionalId(string value, string field) => value.Length == 0 ? null : RequiredId(value, field);

    public static Guid RequiredId(string value, string field)
    {
        if (!Guid.TryParseExact(value, "D", out var id) || id.Version != 7)
        {
            throw Invalid($"{field} must be a UUIDv7.");
        }

        return id;
    }

    public static string Text(string value, string field, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Contains('\0'))
        {
            throw Invalid($"{field} is required and must be at most {maxLength} characters.");
        }

        return value;
    }

    public static DateOnly Date(string value, string field)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date == DateOnly.MinValue || date == DateOnly.MaxValue)
        {
            throw Invalid($"{field} must be a date in yyyy-MM-dd format.");
        }

        return date;
    }

    public static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}
