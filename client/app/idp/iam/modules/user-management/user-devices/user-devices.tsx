import { SessionListCard } from "@blocks-idp/iam/security/components/session-list-card";
import { SignOutEverywhere } from "@blocks-idp/iam/security/components/sign-out-everywhere";

type DevicesProps = {
  id: string;
  projectKey: string;
};

// The profile page's own Sessions tab: the signed-in person's sessions, with "Sign out everywhere" above them.
export const UserDevices = ({ id }: DevicesProps) => {
  return (
    <div className="flex h-full min-h-0 flex-col gap-3">
      <div className="flex justify-end">
        <SignOutEverywhere />
      </div>
      <div className="min-h-0 flex-1">
        <SessionListCard showSignOut userId={id} />
      </div>
    </div>
  );
};
