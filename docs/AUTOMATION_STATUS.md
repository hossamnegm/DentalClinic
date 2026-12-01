# DentalClinic automated handoff — activation checklist

## What this workflow does
- Runs Claude Code GitHub Action when a trusted owner or ChatGPT connector raises an explicitly approved issue containing both **@claude** and **[dentalclinic:approved-task]**.
- Responds to a trusted @claude mention in issue comments, PR inline comments, or PR review bodies.
- Does not merge, deploy, or invoke an independent AI reviewer. See CLAUDE.md for development rules.
- A separate ChatGPT automation checks PRs, including drafts, once an hour, reviews code against the documentation, and can leave GitHub review feedback. It is not an instant event hook.

## Required one-time owner setup
1. Install/authorize the official Claude GitHub App for hossamnegm/DentalClinic.
2. Configure **one** supported secret in GitHub Settings > Secrets and variables > Actions:
   - Claude subscription: set **variable** CLAUDE_AUTH_MODE = oauth and **secret** CLAUDE_CODE_OAUTH_TOKEN.
   - Anthropic Console API: leave CLAUDE_AUTH_MODE unset (or set api) and set **secret** ANTHROPIC_API_KEY.
3. Merge this PR yourself only after reviewing the permissions. The first live issue can trigger Claude and incur usage costs.
4. Verify GitHub Actions is enabled in this private repository.
5. Open a small test issue authored by the owner, with this body:

    @claude
    [dentalclinic:approved-task]
    Please inspect the repository and comment with a short implementation readiness report.
    Do not change files or open any PR for this test.

6. Observe the workflow in GitHub Actions and Claude's issue reply. Then test a reviewed implementation issue on a separate branch.

## Security notes
- Only events from hossamnegm or chatgpt-codex-connector[bot] can reach the agent job.
- Using allowed_bots for ChatGPT is deliberately narrow but Anthropic warns bots can bypass certain default write-access checks. Do not broaden this allowlist.
- No auto-merge, production deploy, or arbitrary PR-generated scripts with secrets.
- GitHub Actions triggered by GITHUB_TOKEN may not generate downstream workflow events; do not assume reviewer comments will trigger Claude until tested.
- Never paste tokens into chat, code, or GitHub comments.

## Current limits
- It is not possible to verify which secret exists with this connected GitHub tool.
- This workflow cannot run successfully until the owner configures its authentication.
- For immediate independent on-push review, configure a separate, read-only OpenAI API reviewer later. The current ChatGPT scheduled review runs hourly.

Official setup: https://code.claude.com/docs/en/github-actions
Official action: https://github.com/anthropics/claude-code-action
