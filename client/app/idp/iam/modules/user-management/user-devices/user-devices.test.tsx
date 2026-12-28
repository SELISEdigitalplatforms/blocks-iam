import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

vi.mock("@blocks-idp/iam/security/components/session-list-card", () => ({
  SessionListCard: ({
    userId,
    showSignOut,
  }: {
    readonly userId?: string;
    readonly showSignOut?: boolean;
  }) => (
    <div data-testid="session-list" data-user-id={userId} data-sign-out={String(showSignOut)} />
  ),
}));
vi.mock("@blocks-idp/iam/security/components/sign-out-everywhere", () => ({
  SignOutEverywhere: () => <span data-testid="sign-out-everywhere" />,
}));

import { UserDevices } from "./user-devices";

describe("UserDevices", () => {
  it("H7: shows Sign out everywhere above the session list of the signed-in person", () => {
    render(<UserDevices id="u1" projectKey="p1" />);

    const button = screen.getByTestId("sign-out-everywhere");
    const list = screen.getByTestId("session-list");

    expect(list).toHaveAttribute("data-user-id", "u1");
    expect(list).toHaveAttribute("data-sign-out", "true");
    expect(button.compareDocumentPosition(list) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(button.parentElement).toHaveClass("justify-end");
  });
});
