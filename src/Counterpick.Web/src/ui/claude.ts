/**
 * What to tell the player about their Claude Code, in one place so the draft screen and
 * Settings say the same thing. Counterpick never signs anyone in: every next step here
 * happens in Claude Code itself, through Anthropic's own sign-in.
 */

import type { ClaudeStatusView } from "../types";
import { esc } from "./atoms";

const TERMINAL = "Open a terminal, run <code>claude</code>, type <code>/login</code> and choose your Claude account.";

/** Short status for a pill. */
export function claudePill(c: ClaudeStatusView | undefined): { label: string; tone: "ok" | "warn" } {
  switch (c?.state) {
    case "ready": return { label: c.plan ? `Ready · ${c.plan}` : "Ready", tone: "ok" };
    case "signedOut": return { label: "Not signed in", tone: "warn" };
    case "apiAccount": return { label: "API account", tone: "warn" };
    case "missing": return { label: "Not installed", tone: "warn" };
    default: return { label: "Unknown", tone: "warn" };
  }
}

/** Title and next step for anything but ready. */
export function claudeHelp(c: ClaudeStatusView | undefined): { title: string; body: string } {
  switch (c?.state) {
    case "missing":
      return {
        title: "Install Claude Code",
        body: `Recommendations and briefs come from Claude, through your own Claude plan. Install Claude Code
          from <code>code.claude.com</code>, then ${TERMINAL.charAt(0).toLowerCase() + TERMINAL.slice(1)}`,
      };
    case "signedOut":
      return {
        title: "Sign in to Claude Code",
        body: `Claude Code is installed but not signed in. ${TERMINAL}`,
      };
    case "apiAccount":
      return {
        title: "Claude Code is on an API account",
        body: `It is signed in with a Console account, which bills API usage. Counterpick uses your Claude plan
          instead. ${TERMINAL}`,
      };
    default:
      return {
        title: "Claude Code could not be checked",
        body: `${c?.detail ? `${esc(c.detail)} ` : ""}Make sure <code>claude</code> runs in a terminal, then check again.`,
      };
  }
}
