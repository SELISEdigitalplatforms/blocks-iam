using Authentication.DomainService.Services;
using Blocks.Genesis.Entities.Iam;
using Iam.DomainService.Accounts;
using Iam.DomainService.Services;

namespace Authentication.DomainService.Authentication
{
    public sealed class MfaAttemptGate : IMfaAttemptGate
    {
        private readonly IAuthenticationRepository _repository;
        private readonly IAccountService? _accountService;
        private readonly IRequestClientInfoProvider? _requestClientInfo;

        public MfaAttemptGate(
            IAuthenticationRepository repository,
            IAccountService? accountService = null,
            IRequestClientInfoProvider? requestClientInfo = null)
        {
            _repository = repository;
            _accountService = accountService;
            _requestClientInfo = requestClientInfo;
        }

        public async Task<GuardedAttempt> CheckAsync(string userId, IdentityConfiguration configuration, Func<Task<bool>> isCorrect)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var threshold = configuration.GetNumberOfWrongAttemptsToLockTheAccount;

            var attempt = await GuardedAttemptRunner.RunAsync(
                threshold,
                () => _repository.TryReserveMfaAttemptAsync(userId, threshold, DateTime.UtcNow),
                isCorrect,
                () => _repository.ReleaseMfaAttemptAsync(userId, DateTime.UtcNow),
                user => user.FailedMfaCount,
                () => _repository.LockAccountIfMfaThresholdReachedAsync(userId, threshold, configuration.AccountLockDurationInMinutes, DateTime.UtcNow));

            // Only the attempt whose update wrote the lock gets LockedNow, so each lock is announced once,
            // whichever MFA step (sign-in, SSO link, signup link, MFA disable) applied it.
            if (attempt.LockedNow != null && _accountService != null)
            {
                var client = _requestClientInfo?.GetCurrent() ?? RequestClientInfo.Empty;
                await _accountService.NotifyAccountLockedAsync(
                    attempt.LockedNow,
                    new AccountLockNotice(AccountLockNotice.FailedMfa, client.DeviceInformation, client.IpAddress));
            }

            return attempt;
        }
    }
}
