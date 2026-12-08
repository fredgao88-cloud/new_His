using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using NewHis.SharedKernel.Exceptions;

namespace NewHis.SharedKernel.Security;

public static class PermissionEndpointExtensions
{
    /// <summary>
    /// 后端独立权限校验过滤器（遵循主文档第 11.1 节：前端权限仅用于展示，后端必须独立执行全部权限校验）。
    /// 拥有 "*" 或任一要求权限点或 ROLE_ADMIN 角色放行，否则返回标准 RFC 9457 403 FORBIDDEN_SCOPE。
    /// </summary>
    public static TBuilder RequireAnyPermission<TBuilder>(this TBuilder builder, params string[] requiredPermissions)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var user = ctx.HttpContext.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                throw new BusinessException(ErrorCodes.Unauthorized, "未登录", "请先登录系统。", 401);
            }

            if (user.IsInRole("ROLE_ADMIN") || user.HasClaim("perm", "*"))
            {
                return await next(ctx);
            }

            var userPerms = user.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (requiredPermissions.Any(p => userPerms.Contains(p)))
            {
                return await next(ctx);
            }

            throw new BusinessException(
                ErrorCodes.ForbiddenScope,
                "无操作权限",
                $"当前账号缺少所需权限（{string.Join(" 或 ", requiredPermissions)}），请联系系统管理员授权。",
                403);
        });
        return builder;
    }
}
