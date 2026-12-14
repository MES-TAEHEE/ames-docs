using System.Security.Claims;
using System.Security.Cryptography;
using AMES.Contracts.Auth;
using AMES.Contracts.Dto;
using AMES.Contracts.Enums;
using AMES.Data.Repositories;
using AMES.Data.Security;
using AMES.Pda.Services;
using AMES.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

namespace AMES.Web.Services;

public sealed class WebPdaSession(
    SignInManager<ApplicationUser> identity,
    AuthRepository employees,
    PopSessionRepository sessions,
    SqlTokenPersistence tokens,
    PdaSettings settings,
    AuthApi api,
    IWebHostEnvironment environment,
    ILogger<WebPdaSession> logger)
{
    public async Task<(string Token, PopSessionDto Session)?> OpenAsync(ClaimsPrincipal principal)
    {
        if (!PortalAuth.IsInternalUser(principal) || principal.Identity?.IsAuthenticated != true)
            return null;

        var user = await identity.ValidateSecurityStampAsync(principal);
        if (user is null || await identity.UserManager.IsLockedOutAsync(user))
            return null;

        var employee = employees.GetEmployeeNo(user.Id);
        if (string.IsNullOrWhiteSpace(employee) ||
            (PdaScenarioUsers.IsTestAccount(employee) && !environment.IsDevelopment()))
            return null;

        var profile = employees.FindByEmployeeNo(employee);
        if (profile is null || profile.IsWorker || profile.UserId != user.Id
            || !string.Equals(profile.AccountStatus, "Active", StringComparison.OrdinalIgnoreCase))
            return null;

        var session = sessions.CreateSession(profile, settings.TerminalId, "", "", AuthMethod.Web);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var accepted = false;
        try
        {
            tokens.Save(token, session);
            var confirmed = await api.VerifySessionAsync(token);
            if (confirmed is null || confirmed.SessionId != session.SessionId
                || confirmed.EmployeeNo != session.EmployeeNo || confirmed.TerminalId != session.TerminalId)
                throw new InvalidOperationException("PDA API did not confirm the web session.");

            sessions.WriteAuthLog(session.TerminalId, session.EmployeeNo, AuthMethod.Web, AuthResult.Ok, null);
            accepted = true;
            return (token, confirmed);
        }
        finally
        {
            if (!accepted) Close(session);
        }
    }

    public void Close(PopSessionDto session)
    {
        try { sessions.CloseSession(session.SessionId, "WEB_CLOSED", session.EmployeeNo); }
        catch (SqlException ex) { logger.LogWarning(ex, "Could not close PDA browser session {SessionId}", session.SessionId); }
    }
}
