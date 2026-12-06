using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Runtime.Configuration;

/// <summary>
/// テナント上限のデプロイ天井と Sandbox の既定の矛盾を、API・Worker・Scheduler の起動時に拒否する。
/// </summary>
/// <remarks>判定は <see cref="TenantLimitDeployment.FindConfigurationErrors"/> に置き、ここは Options の検証へつなぐだけにする。</remarks>
/// <param name="sandbox">Sandbox の既定。</param>
internal sealed class TenantLimitCeilingOptionsValidator(IOptions<TenantLimitSandboxSettings> sandbox)
    : IValidateOptions<TenantLimitCeilingOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TenantLimitCeilingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = sandbox.Value.FindConfigurationErrors(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
