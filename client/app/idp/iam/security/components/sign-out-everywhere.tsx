import { useRef, useState } from "react";
import { useT } from "@seliseblocks/genesis-os/i18n";
import { Button } from "@/components/ui-kits/button/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
} from "@/components/ui-kits/dialog/dialog";
import { showErrorToast } from "@/hooks/use-toast";
import { useAuthStore } from "@/store/useAuthStore";
import { useLogoutAll } from "@blocks-idp/authentication/hooks/use-auth";

const IAM_SECURITY_MODULE = "iam.security";

/**
 * "Sign out everywhere" on the own Sessions tab: ends every session of the signed-in person, this device
 * included, through `POST /api/auth/logout-all`, then opens the sign-in page.
 */
export const SignOutEverywhere = () => {
  const { t } = useT(IAM_SECURITY_MODULE);
  const [open, setOpen] = useState(false);
  const { mutateAsync, isPending } = useLogoutAll();
  // Set synchronously, so a second click in the same frame, before isPending re-renders, sends nothing.
  const sending = useRef(false);

  const handleOpenChange = (next: boolean) => {
    // While the request is pending the dialog stays open: Escape and outside clicks are ignored.
    if (!next && (sending.current || isPending)) return;
    setOpen(next);
  };

  const handleConfirm = async () => {
    if (sending.current) return;
    sending.current = true;
    try {
      await mutateAsync();
      // Every session ended, this one too: the same exit as disabling MFA.
      useAuthStore.getState().reset();
      globalThis.location.assign("/login");
    } catch (error) {
      showErrorToast({
        errors:
          typeof error === "object" && error !== null && "errors" in error
            ? (error as { errors: unknown }).errors
            : t("SESSION_LIST_CARD.SOMETHING_WENT_WRONG"),
      });
      sending.current = false;
    }
  };

  return (
    <Dialog open={open} onOpenChange={handleOpenChange}>
      <DialogTrigger asChild>
        <Button variant="outline" size="sm">
          {t("SIGN_OUT_EVERYWHERE.BUTTON")}
        </Button>
      </DialogTrigger>
      <DialogContent className="sm:max-w-[400px]">
        <DialogHeader>
          <DialogTitle>{t("SIGN_OUT_EVERYWHERE.TITLE")}</DialogTitle>
          <DialogDescription>{t("SIGN_OUT_EVERYWHERE.DESCRIPTION")}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button variant="outline" onClick={() => handleOpenChange(false)} disabled={isPending}>
            {t("common:CANCEL")}
          </Button>
          <Button variant="destructive" onClick={handleConfirm} disabled={isPending}>
            {isPending ? t("SESSION_LIST_CARD.SIGNING_OUT") : t("SIGN_OUT_EVERYWHERE.BUTTON")}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
};
