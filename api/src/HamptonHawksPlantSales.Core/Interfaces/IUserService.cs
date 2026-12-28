using HamptonHawksPlantSales.Core.DTOs;
using HamptonHawksPlantSales.Core.Enums;

namespace HamptonHawksPlantSales.Core.Interfaces;

public interface IUserService
{
    Task<UserResponse> CreateAsync(CreateUserRequest request);
    Task<UserResponse?> GetByIdAsync(Guid id);

    /// <summary>
    /// A value that changes whenever the user's password does (a one-way digest of the
    /// stored hash, never the hash). Put in the session cookie at login and compared on
    /// every request, so a password reset ends the sessions signed in with the old
    /// password. Null when the user does not exist.
    /// </summary>
    Task<string?> GetSessionStampAsync(Guid id);
    Task<UserResponse?> GetByUsernameAsync(string username);
    Task<IEnumerable<UserResponse>> GetAllAsync();
    Task<UserResponse> UpdateAsync(Guid id, UpdateUserRequest request);
    Task<UserResponse> DisableAsync(Guid id);
    Task<UserResponse> ResetPasswordAsync(Guid id, string newPassword);
    Task<UserResponse> AssignRolesAsync(Guid id, IEnumerable<AppRole> roles);
    Task<bool> DeleteAsync(Guid id);
    Task<UserResponse?> ValidateCredentialsAsync(string username, string password);
}
