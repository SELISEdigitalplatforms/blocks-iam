using Blocks.Genesis;
using Iam.DomainService.Dtos;
using Iam.DomainService.Entities;
using Iam.DomainService.Utilities;
using Mfa.DomainService.Configuration;
using Mfa.DomainService.Entities;
using Mfa.DomainService.Services;
using Mfa.DomainService.Shared;
using Blocks.Genesis.Entities.Iam;

namespace Mfa.DomainService.OTP.Services
{
    public class EmailOtpService : IOtpService, IEmailCodeSender
    {
        private readonly ICacheClient _cacheClient;
        private readonly IMfaConfigurationService _configurationService;
        private readonly IMessageClient _messageClient;

        private const int DefaultLifeCycleInSecond = 300;
        private const int ResendCooldownInSecond = 60;
        private const string DefaultMfaTemplate = "MfaViaEmail";
        private const string MessageKey = "message";
        private const string InvalidTwoFactorIdError = "invalid_two_factor_id";

        public EmailOtpService(ICacheClient cacheClient,
                               IMfaConfigurationService configurationService,
                               IMessageClient messageClient)
        {
            _cacheClient = cacheClient;
            _configurationService = configurationService;
            _messageClient = messageClient;
        }

        public Task<OtpGenerationResponse> GenerateAsync(UserInfo userInfo, string? sendPhoneNumberAsEmailDomain = null)
            => GenerateCoreAsync(userInfo, sendPhoneNumberAsEmailDomain, mailPurpose: null, resendCooldownSeconds: null);

        public Task<OtpGenerationResponse> GenerateCodeAsync(UserInfo userInfo, EmailCodeOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.MailPurpose != null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(options.MailPurpose, nameof(options));
            }

            if (options.ResendCooldownSeconds is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), options.ResendCooldownSeconds, "A resend cool-down must be positive.");
            }

            return GenerateCoreAsync(userInfo, sendPhoneNumberAsEmailDomain: null, options.MailPurpose, options.ResendCooldownSeconds);
        }

        private async Task<OtpGenerationResponse> GenerateCoreAsync(
            UserInfo userInfo, string? sendPhoneNumberAsEmailDomain, string? mailPurpose, int? resendCooldownSeconds)
        {
            var (email, sendPhoneNumberAsEmail, deliveryError) = ResolveDelivery(userInfo, sendPhoneNumberAsEmailDomain);
            if (deliveryError != null)
            {
                return deliveryError;
            }

            var context = MfaAuthenticationContext.Create(Guid.NewGuid().ToString(), userInfo.ItemId ?? string.Empty, UserMfaType.Email);
            context.SendPhoneNumberAsEmailDomain = sendPhoneNumberAsEmail ? sendPhoneNumberAsEmailDomain : null;
            context.ExpiresAtUtc = context.LastSentUtc.AddSeconds(DefaultLifeCycleInSecond);
            context.MailPurpose = mailPurpose;
            context.ResendCooldownSeconds = resendCooldownSeconds;

            await _cacheClient.AddStringValueAsync(context.MfaId ?? string.Empty, context.Sterilize(), DefaultLifeCycleInSecond);

            var result = await SendMfaCodeAsync(email ?? string.Empty, context.MfaCode ?? string.Empty, userInfo.Language ?? "en-US", sendPhoneNumberAsEmail, mailPurpose);

            return new OtpGenerationResponse { MfaId = context.MfaId, IsSuccess = result };
        }

        public async Task<OtpGenerationResponse> ResendAsync(string mfaId, UserInfo userInfo, string? sendPhoneNumberAsEmailDomain = null)
        {
            if (string.IsNullOrWhiteSpace(mfaId) || !await _cacheClient.KeyExistsAsync(mfaId))
            {
                return new OtpGenerationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { MessageKey, InvalidTwoFactorIdError } } };
            }

            var raw = await _cacheClient.GetStringValueAsync(mfaId);
            if (!MfaAuthenticationContext.TryDeserialize(raw, out var context))
            {
                // Not a code-based challenge (e.g. a TOTP session) — nothing to resend.
                return new OtpGenerationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { MessageKey, "resend_not_supported" } } };
            }

            // A resend may change the code but never the life of the challenge: the expiry is the
            // one fixed at creation. A challenge written before ExpiresAtUtc existed derives it.
            var expiresAtUtc = context.ExpiresAtUtc != default
                ? context.ExpiresAtUtc
                : context.LastSentUtc.AddSeconds(DefaultLifeCycleInSecond);
            var remainingSeconds = (int)Math.Ceiling((expiresAtUtc - DateTime.UtcNow).TotalSeconds);
            if (remainingSeconds <= 0)
            {
                await _cacheClient.RemoveKeyAsync(mfaId);
                return new OtpGenerationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { MessageKey, InvalidTwoFactorIdError } } };
            }

            // The spacing the code was sent with (an account verification code chooses its own), else the default.
            var cooldown = TimeSpan.FromSeconds(
                context.ResendCooldownSeconds is int chosen && chosen > 0 ? chosen : ResendCooldownInSecond);
            var elapsed = DateTime.UtcNow - context.LastSentUtc;
            if (elapsed < cooldown)
            {
                var retryAfter = (int)Math.Ceiling((cooldown - elapsed).TotalSeconds);
                return new OtpGenerationResponse
                {
                    IsSuccess = false,
                    MfaId = mfaId,
                    Errors = new Dictionary<string, string>
                    {
                        { MessageKey, "resend_too_soon" },
                        { "retry_after_seconds", retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                    }
                };
            }

            // The stored domain takes precedence so a resend re-routes to SMS even when the
            // caller omits it; an explicit caller value still wins when provided.
            var effectiveDomain = !string.IsNullOrWhiteSpace(sendPhoneNumberAsEmailDomain)
                ? sendPhoneNumberAsEmailDomain
                : context.SendPhoneNumberAsEmailDomain;

            var (email, sendPhoneNumberAsEmail, deliveryError) = ResolveDelivery(userInfo, effectiveDomain);
            if (deliveryError != null)
            {
                return deliveryError;
            }

            // Regenerate the code under the SAME mfa_id (the previous code stops working) and keep
            // the ORIGINAL expiry, so the caller keeps the id it already has.
            context.MfaCode = MfaAuthenticationContext.GenerateSecureRandomNumber();
            context.LastSentUtc = DateTime.UtcNow;
            context.ExpiresAtUtc = expiresAtUtc;
            context.SendPhoneNumberAsEmailDomain = sendPhoneNumberAsEmail ? effectiveDomain : null;

            await _cacheClient.AddStringValueAsync(mfaId, context.Sterilize(), remainingSeconds);

            // A code sent with a chosen template is re-sent with that template.
            var result = await SendMfaCodeAsync(email ?? string.Empty, context.MfaCode ?? string.Empty, userInfo.Language ?? "en-US", sendPhoneNumberAsEmail, context.MailPurpose);

            return new OtpGenerationResponse { MfaId = mfaId, IsSuccess = result };
        }

        private static (string? Email, bool SendPhoneNumberAsEmail, OtpGenerationResponse? Error) ResolveDelivery(UserInfo userInfo, string? sendPhoneNumberAsEmailDomain)
        {
            if (string.IsNullOrWhiteSpace(sendPhoneNumberAsEmailDomain))
            {
                return (userInfo.Email, false, null);
            }

            if (string.IsNullOrWhiteSpace(userInfo.PhoneNumber))
            {
                return (null, false, new OtpGenerationResponse { IsSuccess = false, Errors = new Dictionary<string, string> { { "phonenumber_not_exist", "PhoneNumber not exist in user for mfa" } } });
            }

            var email = $"{userInfo.PhoneNumber.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("+", "00", StringComparison.Ordinal)}@{sendPhoneNumberAsEmailDomain}";
            return (email, true, null);
        }

        private async Task<bool> SendMfaCodeAsync(string email, string code, string language, bool sendPhoneNumberAsEmail = false, string? mailPurpose = null)
        {
            var purpose = mailPurpose;
            if (string.IsNullOrWhiteSpace(purpose))
            {
                var configuration = await _configurationService.GetAsync();
                purpose = !string.IsNullOrWhiteSpace(configuration?.MfaTemplate?.TemplateName) ? configuration.MfaTemplate.TemplateName : DefaultMfaTemplate;
            }

            var sendMailCommand = new SendMail
            {
                Cc = Array.Empty<string>(),
                Bcc = Array.Empty<string>(),
                BodyDataContext = new Dictionary<string, string>
                                {
                                   { "TwoFactorCode", code }
                                },

                Purpose = purpose,
                Language = language,
                To = [email],
                SendPhoneNumberAsEmail = sendPhoneNumberAsEmail
            };

            await _messageClient.SendToConsumerAsync(new ConsumerMessage<SendMail>
            {
                ConsumerName = IdpConstants.MailQueue,
                Payload = sendMailCommand
            });

            return true;
        }

        public async Task<OtpVerificationResponse> VerifyAsync(VerifyOtpRequest request)
        {
            var isKeyExist = await _cacheClient.KeyExistsAsync(request.MfaId ?? string.Empty);

            if (!isKeyExist)
            {
                return new OtpVerificationResponse { Errors = new Dictionary<string, string> { { MessageKey, InvalidTwoFactorIdError } } };
            }

            var keyValue = await _cacheClient.GetStringValueAsync(request.MfaId ?? string.Empty);
            if (!MfaAuthenticationContext.TryDeserialize(keyValue, out var mfaContext))
            {
                // Not a code-based challenge (e.g. a TOTP session): this service cannot verify it.
                return new OtpVerificationResponse { Errors = new Dictionary<string, string> { { MessageKey, InvalidTwoFactorIdError } } };
            }

            // Single use: of parallel submits with the right code, only the one that really
            // deleted the challenge passes.
            if (CodesMatch(mfaContext.MfaCode, request.VerificationCode)
                && await _cacheClient.RemoveKeyAsync(request.MfaId ?? string.Empty))
            {
                return new OtpVerificationResponse { IsSuccess = true, IsValid = true, UserId = mfaContext.UserId };
            }

            // The owner is returned on failure too, so every caller can count the wrong code
            // against the right account; the controllers never send it to the client.
            return new OtpVerificationResponse { UserId = mfaContext.UserId, Errors = new Dictionary<string, string> { { MessageKey, "invalid_two_factor_code" } } };
        }

        private static bool CodesMatch(string? expected, string? supplied)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied))
            {
                return false;
            }

            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expected),
                System.Text.Encoding.UTF8.GetBytes(supplied));
        }
    }
}
