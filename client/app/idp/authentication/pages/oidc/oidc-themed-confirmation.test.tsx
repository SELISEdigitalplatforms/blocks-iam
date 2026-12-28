import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

vi.mock("@/components/appearance-controls/appearance-controls", () => ({
  AppearanceControls: () => null,
}));

import {
  normalizeOidcUiTemplate,
  type IOidcUiTemplate,
} from "@blocks-idp/authentication/models/oidc-ui-template";
import { OidcThemedConfirmation } from "./oidc-themed-confirmation";

const supportLink = (supportLinkUrl: string | null) => {
  const template = normalizeOidcUiTemplate({
    pages: { shared: { supportLinkText: "Ask our team", supportLinkUrl } },
  } as unknown as IOidcUiTemplate);
  render(<OidcThemedConfirmation template={template} title="Email sent" subtitle="Check your inbox" />);
  return screen.getByRole("link", { name: "Ask our team" });
};

describe("OidcThemedConfirmation support link (blocks-iam#738)", () => {
  it("opens the tenant's support page in a new tab", () => {
    const link = supportLink("https://tenant.example/support");
    expect(link).toHaveAttribute("href", "https://tenant.example/support");
    expect(link).toHaveAttribute("target", "_blank");
    expect(link).toHaveAttribute("rel", "noreferrer");
  });

  it("opens the mail app for an email address, without a new tab", () => {
    const link = supportLink("mailto:support@tenant.example");
    expect(link).toHaveAttribute("href", "mailto:support@tenant.example");
    expect(link).not.toHaveAttribute("target");
  });

  it("keeps the Blocks documentation when the tenant has set none", () => {
    expect(supportLink(null)).toHaveAttribute("href", "https://docs.seliseblocks.com/");
  });
});
