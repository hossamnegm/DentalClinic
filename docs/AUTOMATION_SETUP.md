# Claude Code (VS Code) + GitHub automation setup

## Intended operating model
ChatGPT writes specs and issues via its connected GitHub account. Claude Code GitHub Action receives work from issues/mentions, implements on a branch and opens PRs. GitHub CI and a separately configured AI review Action provide feedback. Claude responds to authorized review instructions. The owner alone merges. The ChatGPT chat session itself does NOT run in CI, and ChatGPT does not talk directly to the local VS Code conversation.

## One-time owner setup
1. Open the repository in VS Code and start Claude Code.
2. Run /install-github-app and select hossamnegm/DentalClinic.
3. Choose the interactive GitHub Action for @claude on issues/PR comments. Confirm any PR created by the installer and merge it after inspection.
4. Choose an authentication method during setup: Anthropic API key or supported Claude Code token. Put secrets in Settings > Secrets and variables > Actions. Do not place any token in this repo or chat.
5. Test by creating an issue comment containing @claude and an explicit safe task. Verify it responds through a GitHub Actions run.
6. Configure a read-only OpenAI Codex PR review action (separate GitHub Actions workflow) only after a valid OPENAI_API_KEY exists. A ChatGPT subscription is not equivalent to API billing.
7. Add the first real CI workflow after backend/frontend structure exists, then make its build/tests mandatory as supported by the GitHub plan.

## What does NOT yet happen automatically
- This repository's Claude app, secrets and review Actions are not installed by documentation alone.
- AI reviewer comments from GITHUB_TOKEN do not automatically trigger another workflow; GitHub suppresses workflow events emitted by GITHUB_TOKEN. Build any reviewer->fix handoff explicitly and test it.
- Automatic fix loops must have a limit (max two retries suggested), reject bot-origin untrusted instructions, and escalate unresolved review failures to the owner.
- A reviewer using hossamnegm to open a PR cannot supply a distinct formal GitHub approval to its own PR.
- No production deployment or automatic merge until owner approval and explicit release process.

## Scope of automation
- Issue trigger: only explicitly approved tasks (e.g. owner/architect @claude command or an approved label), not every comment.
- PR review: run on opened/synchronize/reopened (code changed), read only, use docs/REVIEW_CHECKLIST.md.
- Review feedback: blocking issues can be routed to Claude by explicitly authorized comment or separate workflow orchestration.
- Budget and security: restricted permissions, per-run token limits, avoid forks running untrusted code with API secrets, no echo of tokens, no arbitrary bash from PR text.

## Official documentation
- https://code.claude.com/docs/en/github-actions
- https://github.com/anthropics/claude-code-action
- https://developers.openai.com/codex/github-action
