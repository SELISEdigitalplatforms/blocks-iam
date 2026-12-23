import { Outlet, useLocation, useSearchParams } from "react-router";
import { createContext, useContext, useEffect, useMemo, ReactNode } from "react";
import { Loader } from "lucide-react";
import { extractOIDCParams } from "@blocks-idp/authentication/utils/oidc-utils";

type OIDCContextType = {
  logoUrl?: string;
  themeColor?: string;
  tenantId?: string;
  userName?: string;
  clientId?: string;
  redirectUri?: string;
  returnUrl?: string;
  scope?: string;
  state?: string;
  nonce?: string;
  isLoading?: boolean;
};

const OIDCContext = createContext<OIDCContextType | undefined>(undefined);

export function useOIDCContext() {
  const context = useContext(OIDCContext);

  if (!context) {
    throw new Error("useOIDCContext must be used within OIDCProvider");
  }

  return {
    logoUrl: context.logoUrl,
    themeColor: context.themeColor || "#124091",
    tenantId: context.tenantId,
    userName: context.userName,
    clientId: context.clientId,
    redirectUri: context.redirectUri,
    returnUrl: context.returnUrl,
    state: context.state,
    scope: context.scope,
    nonce: context.nonce,
    isLoading: context.isLoading || false,
  };
}

const OIDC_FLOW_PARAMS_KEY = "oidc-flow-params";

/**
 * Drops the remembered tenant when the server has said it does not exist (404), so a mistyped
 * or stale tenant_id is not reused as the fallback on later visits. Only that tenant is dropped:
 * if another page has since remembered a different one, it is kept.
 */
export function forgetStoredOidcTenant(tenantId: string | undefined) {
  if (!tenantId) return;
  try {
    const storedStr = localStorage.getItem(OIDC_FLOW_PARAMS_KEY);
    if (!storedStr) return;
    const stored = JSON.parse(storedStr) as OIDCContextType;
    if (stored.tenantId !== tenantId) return;
    const { tenantId: _dropped, ...rest } = stored;
    localStorage.setItem(OIDC_FLOW_PARAMS_KEY, JSON.stringify(rest));
  } catch {
    localStorage.removeItem(OIDC_FLOW_PARAMS_KEY);
  }
}

function OIDCProvider({ children }: { children: ReactNode }) {
  const location = useLocation();
  const [searchParams] = useSearchParams();

  // Recomputed whenever the route or its query changes: the URL wins, and only branding fields
  // fall back to the copy persisted by an earlier page of the flow.
  const params = useMemo<OIDCContextType>(() => {
    const urlParams = extractOIDCParams(true);

    let stored: OIDCContextType = {};
    try {
      const storedStr = localStorage.getItem(OIDC_FLOW_PARAMS_KEY);
      if (storedStr) {
        stored = JSON.parse(storedStr);
      }
    } catch (e) {
      console.error("Failed to parse stored params:", e);
    }

    // Only branding/context fields are safe to persist across page loads and reused
    // as a fallback. clientId/redirectUri/returnUrl/state/scope/nonce are single-flow
    // values: every in-flow navigation already re-supplies them via the URL (see
    // buildOIDCNavigationUrl), so falling back to a stored copy only risks replaying
    // a stale, unrelated flow (e.g. an old device-flow returnUrl) into a new login.
    const mergedParams: OIDCContextType = {
      tenantId: urlParams.tenantId || stored.tenantId,
      userName: urlParams.userName || stored.userName,
      logoUrl: urlParams.logoUrl || stored.logoUrl,
      themeColor: urlParams.themeColor || stored.themeColor || "#124091",
      clientId: urlParams.clientId,
      redirectUri: urlParams.redirectUri,
      returnUrl: urlParams.returnUrl,
      state: urlParams.state,
      scope: urlParams.scope,
      nonce: urlParams.nonce,
      isLoading: false,
    };

    return mergedParams;
    // searchParams/pathname are what extractOIDCParams reads through window.location.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [location.pathname, searchParams]);

  useEffect(() => {
    const persistableParams = {
      tenantId: params.tenantId,
      userName: params.userName,
      logoUrl: params.logoUrl,
      themeColor: params.themeColor,
    };

    const hasAnyPersistableParams = Object.values(persistableParams).some(
      (value) => value && value !== "#124091",
    );

    if (hasAnyPersistableParams) {
      localStorage.setItem(OIDC_FLOW_PARAMS_KEY, JSON.stringify(persistableParams));
    }
  }, [params]);

  return <OIDCContext.Provider value={params}>{children}</OIDCContext.Provider>;
}

function OidcLayoutContent() {
  const { themeColor, isLoading } = useOIDCContext();

  if (isLoading) {
    return (
      <div className="flex min-h-screen items-center justify-center">
        <Loader className="h-12 w-12 animate-spin text-gray-500" />
      </div>
    );
  }

  return (
    <div
      className="h-screen overflow-hidden"
      style={{ "--theme-color": themeColor } as React.CSSProperties}
    >
      <Outlet />
    </div>
  );
}

export function OidcLayout() {
  return (
    <OIDCProvider>
      <OidcLayoutContent />
    </OIDCProvider>
  );
}

export { OIDCProvider };


// const OIDCContext = createContext<OIDCContextType | undefined>(undefined);


//   return {
//     logoUrl: context.logoUrl,
//     themeColor: context.themeColor || "#124091",
//     projectKey: context.projectKey,
//     userName: context.userName,
//     clientId: context.clientId,
//     redirectUri: context.redirectUri,
//     state: context.state,
//     scope: context.scope,
//     nonce: context.nonce,
//     isLoading: context.isLoading || false,
//   };
// }


//   const [params, setParams] = useState<OIDCContextType>({
//     themeColor: "#124091",
//     isLoading: true,
//   });


//     const mergedParams: OIDCContextType = {
//       projectKey: urlParams.projectKey || stored.projectKey,
//       userName: urlParams.userName || stored.userName,
//       logoUrl: urlParams.logoUrl || stored.logoUrl,
//       themeColor: urlParams.themeColor || stored.themeColor || "#124091",
//       clientId: urlParams.clientId || stored.clientId,
//       redirectUri: urlParams.redirectUri || stored.redirectUri,
//       state: urlParams.state || stored.state,
//       scope: urlParams.scope || stored.scope,
//       nonce: urlParams.nonce || stored.nonce,
//       isLoading: false,
//     };


//   return (
//     <div
//       className="flex min-h-screen flex-col items-center py-[24px] lg:py-[64px] xl:px-[154px]"
//       style={{ "--theme-color": themeColor } as React.CSSProperties}
//     >
//       <div className="flex w-full items-center justify-center">
//         <Logo
//           src={logoUrl || "/Logo.svg"}
//           alt="OIDC Logo"
//           width={128}
//           height={55}
//           className="max-h-[55px] max-w-[128px]"
//         />
//       </div>
//       <div className="mt-[20px] flex w-full flex-col justify-center gap-0 md:px-[24px] lg:mt-[70px] lg:flex-row lg:gap-20 lg:px-0 2xl:mt-[80px]">
//         <div>
//           <Outlet />
//         </div>
//       </div>
//     </div>
//   );
// }


// export { OIDCProvider };
