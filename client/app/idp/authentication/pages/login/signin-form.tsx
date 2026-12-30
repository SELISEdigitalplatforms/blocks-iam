import {
  Form,
  FormControl,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from "@/components/ui-kits/form/form";
import { getRuntimeEnv } from "@/lib/runtime-env";
import { useForm } from "react-hook-form";
import { signinFormDefaultValue, signinFormSchema } from "./schema";
import { zodResolver } from "@hookform/resolvers/zod";
import { Input } from "@/components/ui-kits/input/input";
import { PasswordInput } from "@/components/password-input";
import { Link } from "react-router";
import { Button } from "@/components/ui-kits/button/button";
import { z } from "zod";
import { useSigninByEmail } from "@blocks-idp/authentication/hooks/use-auth";
import { useAuthStore } from "@seliseblocks/genesis-os";
import { showErrorToast } from "@/hooks/use-toast";
import { useNavigate } from "react-router";
import { useState } from "react";
import { useT } from "@seliseblocks/genesis-os/i18n";
import { Captcha } from "@/components/captcha";
import { useCaptcha } from "@blocks-idp/captcha/hooks/use-captcha";
import { isErrorWithErrors } from "@/lib/error";
import {
  buildOIDCNavigationUrl,
  getCurrentOIDCParams,
} from "@blocks-idp/authentication/utils/oidc-utils";
import { useOidcUiConfig } from "@blocks-idp/authentication/hooks/use-oidc-ui-config";

type SigninFormProps = {
  mode?: "default" | "oidc";
  oidcContext?: {
    clientId?: string;
    scope?: string;
    state?: string;
    nonce?: string;
    redirectUri?: string;
  };
};

export const SigninForm = ({ mode = "default", oidcContext }: SigninFormProps) => {
  const { t } = useT("iam.login");
  const navigate = useNavigate();
  const { setAuthenticated } = useAuthStore();
  const [captchaRequired, setCaptchaRequired] = useState(false);
  const [captchaSiteKey, setCaptchaSiteKey] = useState<string | undefined>(undefined);
  const form = useForm({
    defaultValues: signinFormDefaultValue,
    resolver: zodResolver(signinFormSchema),
  });
  const { isPending, mutateAsync } = useSigninByEmail();
  // The tenant this form signs in to: the URL tenant_id, the tenant path, then BLOCKS_X_BLOCKS_KEY.
  const { usableCaptcha, captchaType: configCaptchaType } = useOidcUiConfig();

  // A usable captcha is shown before the first submit (the server asks for it on every attempt);
  // otherwise only after the server answers captcha_enabled, with the site key it sent.
  const googleSiteKey =
    usableCaptcha?.siteKey || captchaSiteKey || getRuntimeEnv("BLOCKS_GOOGLE_SITE_KEY") || "";
  const {
    captcha,
    code: captchaCode,
    reset: resetCaptcha,
  } = useCaptcha({
    siteKey: googleSiteKey,
    type: usableCaptcha?.type ?? configCaptchaType ?? "reCaptcha-v2-checkbox",
  });
  const isTokenNeed = !!usableCaptcha || captchaRequired;

  const buildRequestPayload = (values: z.infer<typeof signinFormSchema>) => {
    const captcha = isTokenNeed && captchaCode ? { captchaCode } : {};
    if (mode !== "oidc") {
      return { ...values, ...captcha };
    }
    return {
      ...values,
      clientId: oidcContext?.clientId,
      scope: oidcContext?.scope,
      state: oidcContext?.state,
      redirectUri: oidcContext?.redirectUri,
      nonce: oidcContext?.nonce,
      ...captcha,
    };
  };

  const showSigninError = (error: unknown) => {
    if (!isErrorWithErrors(error)) {
      showErrorToast({ errors: t("SIGNIN_FORM.SOMETHING_WENT_WRONG") });
      return;
    }
    const errs = error.errors;
    const errorCode = errs?.error;
    if (errorCode === "captcha_enabled" || errorCode === "captcha_invalid") {
      setCaptchaRequired(true);
      if (errs?.captcha_site_key) {
        setCaptchaSiteKey(String(errs.captcha_site_key));
      }
      resetCaptcha();
    }
    if (errorCode === "organization_disabled") {
      showErrorToast({ errors: t("iam.shared:ORGANIZATION.DISABLED_MESSAGE") });
      return;
    }
    showErrorToast({ errors: errs?.error_description || t("SIGNIN_FORM.SOMETHING_WENT_WRONG") });
  };

  const onSubmitHandler = async (values: z.infer<typeof signinFormSchema>) => {
    try {
      const requestPayload = buildRequestPayload(values);

      const res = await mutateAsync(
        requestPayload as z.infer<typeof signinFormSchema> & { captchaCode?: string },
      );
      setCaptchaRequired(false);
      setCaptchaSiteKey(undefined);
      resetCaptcha();

      // The challenge is a 200 carrying `error: "mfa_enabled"`, so it resolves here
      // rather than throwing into the catch below. Gate on mfa_id: the enrollment
      // branch (403 mfa_enrollment_required) issues no challenge and does throw.
      if (res.mfa_required && res.mfa_id) {
        const mfaPath = `/mfa-check?mfa_id=${encodeURIComponent(res.mfa_id)}&mfa_type=${res.mfa_type ?? 0}`;
        return navigate(mode === "oidc" ? buildOIDCNavigationUrl(mfaPath) : mfaPath);
      }

      // A portal sign-in into a disabled organization stays here; an OIDC login goes on
      // and the client app shows the status.
      if (mode !== "oidc" && res.org_status === "disabled") {
        showErrorToast({ errors: t("iam.shared:ORGANIZATION.DISABLED_MESSAGE") });
        return;
      }

      // Root tenant FE uses only HttpOnly cookies; no token handling from response needed

      setAuthenticated();
      if (mode === "oidc") {
        const params = getCurrentOIDCParams();
        params.set("userName", values.username);
        navigate(`/oidc/permission?${params.toString()}`);
      } else {
        navigate("/app/profile");
      }
    } catch (error: unknown) {
      showSigninError(error);
    }
  };

  const forgotPasswordUrl =
    mode === "oidc"
      ? (() => {
          const target = buildOIDCNavigationUrl("/forgot-password");
          return `${target}${target.includes("?") ? "&" : "?"}mode=oidc`;
        })()
      : "/forgot-password";

  return (
    <Form {...form}>
      <form onSubmit={form.handleSubmit(onSubmitHandler)} className="flex flex-col gap-4">
        <FormField
          control={form.control}
          name="username"
          render={({ field }) => (
            <FormItem>
              <FormLabel>{t("common:EMAIL")}</FormLabel>
              <FormControl>
                <Input placeholder={t("SIGNIN_FORM.EMAIL_PLACEHOLDER")} {...field} />
              </FormControl>
              <FormMessage />
            </FormItem>
          )}
        />
        <FormField
          control={form.control}
          name="password"
          render={({ field }) => (
            <FormItem>
              <FormLabel>{t("SIGNIN_FORM.PASSWORD_LABEL")}</FormLabel>
              <FormControl>
                <PasswordInput placeholder={t("SIGNIN_FORM.PASSWORD_PLACEHOLDER")} {...field} />
              </FormControl>
              <FormMessage />
            </FormItem>
          )}
        />

        <Link to={forgotPasswordUrl} className="ml-auto inline-block text-sm text-primary">
          {t("SIGNIN_FORM.FORGOT_PASSWORD")}
        </Link>

        {isTokenNeed && googleSiteKey && <Captcha {...captcha} />}

        <Button
          type="submit"
          variant="primary"
          className="w-full rounded"
          disabled={isPending || (isTokenNeed && !captchaCode)}
        >
          {t("SIGNIN_FORM.LOG_IN")}
        </Button>
      </form>
    </Form>
  );
};
