import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  logoutAll: vi.fn(),
  isPending: false,
  reset: vi.fn(),
  showError: vi.fn(),
}));

vi.mock("@blocks-idp/authentication/hooks/use-auth", () => ({
  useLogoutAll: () => ({ mutateAsync: h.logoutAll, isPending: h.isPending }),
}));
vi.mock("@/store/useAuthStore", () => ({
  useAuthStore: { getState: () => ({ reset: h.reset }) },
}));
vi.mock("@/hooks/use-toast", () => ({
  showErrorToast: (a: unknown) => h.showError(a),
}));

import { SignOutEverywhere } from "./sign-out-everywhere";

const assign = vi.fn();

const openDialog = () => {
  fireEvent.click(screen.getByRole("button", { name: "Sign out everywhere" }));
  return screen.getByRole("dialog");
};

const confirmButton = () =>
  within(screen.getByRole("dialog")).getByRole("button", {
    name: /Sign out everywhere|Signing out/,
  });

beforeEach(() => {
  vi.clearAllMocks();
  h.isPending = false;
  vi.spyOn(globalThis, "location", "get").mockReturnValue({ ...globalThis.location, assign });
});

describe("SignOutEverywhere", () => {
  it("H8: opens a dialog that names this device and sends nothing before the confirmation", () => {
    render(<SignOutEverywhere />);

    const dialog = openDialog();

    expect(screen.getByRole("heading", { name: "Sign out everywhere?" })).toBeInTheDocument();
    expect(dialog).toHaveTextContent("This ends your sessions on all devices, including this one.");
    expect(dialog).toHaveAccessibleDescription(
      "This ends your sessions on all devices, including this one. You will need to sign in again.",
    );
    expect(h.logoutAll).not.toHaveBeenCalled();
  });

  it("H8: Cancel closes the dialog, sends nothing and gives the focus back to the button", async () => {
    render(<SignOutEverywhere />);
    openDialog();

    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));

    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(h.logoutAll).not.toHaveBeenCalled();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Sign out everywhere" })).toHaveFocus(),
    );
  });

  it("H9: on success it sends one logout-all, resets the auth store and opens the sign-in page", async () => {
    h.logoutAll.mockResolvedValue(undefined);
    render(<SignOutEverywhere />);
    openDialog();

    fireEvent.click(confirmButton());

    await waitFor(() => expect(assign).toHaveBeenCalledWith("/login"));
    expect(h.logoutAll).toHaveBeenCalledTimes(1);
    expect(h.reset).toHaveBeenCalledTimes(1);
    expect(h.showError).not.toHaveBeenCalled();
  });

  it("C11: on failure it shows the error toast, keeps the dialog open and allows a repeat", async () => {
    h.logoutAll
      .mockRejectedValueOnce({ errors: { error: "server_error" } })
      .mockResolvedValueOnce(undefined);
    render(<SignOutEverywhere />);
    openDialog();

    fireEvent.click(confirmButton());

    await waitFor(() =>
      expect(h.showError).toHaveBeenCalledWith({ errors: { error: "server_error" } }),
    );
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    expect(h.reset).not.toHaveBeenCalled();
    expect(assign).not.toHaveBeenCalled();

    fireEvent.click(confirmButton());

    await waitFor(() => expect(assign).toHaveBeenCalledWith("/login"));
    expect(h.logoutAll).toHaveBeenCalledTimes(2);
  });

  it("C11: an error without details shows the generic message", async () => {
    h.logoutAll.mockRejectedValue(new Error("network"));
    render(<SignOutEverywhere />);
    openDialog();

    fireEvent.click(confirmButton());

    await waitFor(() =>
      expect(h.showError).toHaveBeenCalledWith({ errors: "Something went wrong" }),
    );
    expect(screen.getByRole("dialog")).toBeInTheDocument();
  });

  it("C12: a second click while the request runs sends nothing more", async () => {
    let finish: () => void = () => undefined;
    h.logoutAll.mockReturnValue(
      new Promise<void>((resolve) => {
        finish = resolve;
      }),
    );
    render(<SignOutEverywhere />);
    openDialog();

    fireEvent.click(confirmButton());
    fireEvent.click(confirmButton());

    expect(h.logoutAll).toHaveBeenCalledTimes(1);
    finish();
    await waitFor(() => expect(assign).toHaveBeenCalledTimes(1));
  });

  it("C12: while pending both buttons are disabled, confirm says Signing out and Escape keeps the dialog open", async () => {
    h.logoutAll.mockReturnValue(new Promise<void>(() => undefined));
    const { rerender } = render(<SignOutEverywhere />);
    const dialog = openDialog();
    fireEvent.click(confirmButton());
    h.isPending = true;
    rerender(<SignOutEverywhere />);

    expect(screen.getByRole("button", { name: "Signing out..." })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Cancel" })).toBeDisabled();

    fireEvent.keyDown(dialog, { key: "Escape" });

    expect(screen.getByRole("dialog")).toBeInTheDocument();
  });
});
