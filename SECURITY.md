# Reporting a security issue

Use [private vulnerability reporting](https://github.com/vent0s/RepoTracker/security/advisories/new).
Include the affected version and the shortest reproduction using synthetic paths and repositories.
Keep credentials, profile data, private remotes, and unedited logs or screenshots out of reports.
Revoke any exposed credentials immediately.

## Before contributing

Review the staged diff, filenames, author and committer, commit message, and images.
Use your GitHub username and GitHub-provided no-reply email for this repository.
On Windows x64 with Git, Node.js 22+ and PowerShell 7, review the hooks and run these commands from the project root.

```powershell
./tools/Install-PrivacyTools.ps1 -EnableHooks
node tools/privacy.mjs --worktree
node tools/privacy.mjs --staged
node --test tests/privacy.test.mjs
```

The installer downloads a checksum-pinned Gitleaks release into the ignored local tools directory.
On other platforms install Gitleaks 8.30.1 on PATH and set `git config --local core.hooksPath .githooks`
after checking for existing hooks. This setting affects only the current clone.

The hooks check staged Git blobs, commit messages, and every incoming commit in each push.
Review the entire reachable history before publishing a new branch. Missing history, unknown
binary formats, invalid UTF-8 and scanner errors stop the audit. PNG and ICO pixels require manual review.
Keep raw evidence and local logs outside Git. Review generated packages separately.

Local hooks can be bypassed. Review the outgoing commits locally before pushing.
The previous [Windows workflow](.github/archive/ci.yml.disabled) is archived and does not run on push.
If a check flags a value, replace it with an example and check every affected commit before pushing.
Never paste the detected value into public issues or shared logs.
