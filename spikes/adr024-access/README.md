# ADR-024 check: Cloudflare Access as the sign-in for a claude.ai connector (bs-4xw.5)

Throwaway test. Nothing here ships. Delete the folder when the question is settled.

**The question.** Can a custom connector in claude.ai, on the web and on the phone, sign in
through Cloudflare Access and then call a tool? If yes, Bosun uses Access. If no, the fallback is
a small Cloudflare Worker that does the sign-in itself (ADR-024, assumption 1).

**Why it needs trying.** The public reports disagree
([anthropics/claude-ai-mcp](https://github.com/anthropics/claude-ai-mcp/issues), read 2026-12-21):

| Report | What it says |
|---|---|
| #410, June 2026, closed as not planned | Sign-in fails in claude.ai; Claude Code works with the same address |
| #980, September 2026, open | Sign-in succeeds, then claude.ai fails to connect |
| #1270 (a comment) and #1275, November 2026 | An Access-protected connector had been working until an outage on 2026-11-13; #1275 was closed as working again |

**How this works.** You do the steps and send back what you see. I decide pass or fail. "Done"
means only that you did the step. The button names come from the documentation and I have not
clicked through them, so if a page looks different, stop and tell me what it shows.

## What this touches

- Creates one Worker, one Access application and, with the Deploy button, one GitHub repository.
  All are removed in the cleanup.
- The Worker is Cloudflare's sample calculator. It has no access to your files, your PC or Bosun.
- No tunnel is created, and Bosun is not involved.
- For the few minutes between steps 1 and 2, anyone with the address could use the calculator.

**Please do not send** passwords, one-time codes, or any address containing `code=` or `token=`.
Your Worker address and team name are fine in our chat, but not in the repository (Invariant I9).

**You need** a Cloudflare account with Zero Trust set up, and a Claude plan that allows a custom
connector (Free allows one).

## Step 1. Create the sample server

1. Open <https://developers.cloudflare.com/agents/guides/remote-mcp-server/> and select
   **Deploy to Workers**.
2. Sign in, keep the suggested name, make the GitHub repository private if asked, and deploy.
3. Copy the Worker's address. It ends in `.workers.dev`.

In PowerShell, with your own address in the first line:

```powershell
$U = "https://remote-mcp-server-authless.YOUR-ACCOUNT.workers.dev/mcp"
curl.exe -s -o NUL -w "%{http_code}`n" $U
```

**Expected:** a number other than `401`, `403` or `000`. The sample is open at this point, and a
plain request without the right headers may well give `400` or `406`. Send me the number.

## Step 2. Put Access in front of it

1. In the Cloudflare dashboard, open **Workers & Pages**, select the Worker, open its **Domains**
   tab, and turn on **Cloudflare Access** for the `workers.dev` address and preview URLs.
2. Open **Zero Trust > Access controls > Applications** and find the new application.
3. Check its policy: **Allow**, with only your own email address.

**Expected:** opening the Worker's address in a private browser window shows a Cloudflare sign-in
page, not the calculator.

## Step 3. Turn on Managed OAuth

1. In the same list, select the three dots beside the application, then **Edit**.
2. Open **Advanced settings** and turn on **Managed OAuth**. Some Cloudflare pages call this tab
   "Additional settings".
3. Under **Allowed redirect URIs**, add exactly `https://claude.ai/api/mcp/auth_callback`.
4. Save, and wait a minute.

Then run:

```powershell
curl.exe -s -i -X POST $U | Select-String "^HTTP|www-authenticate"
```

**Expected:** a `401` line, and a `www-authenticate` line containing `resource_metadata=`. Send me
both lines. If there is no `resource_metadata`, stop here: claude.ai cannot find the sign-in
without it.

## Step 4. Add the connector on the web

1. Open <https://claude.ai/customize/connectors>, select **+ Add**, then **Add custom connector**.
2. Paste the full address, including `/mcp`, and select **Continue**.
3. For the sign-in method choose **OAuth**, then **Automatic registration (DCR)** if asked.
4. Add it, select **Connect**, and complete the Cloudflare sign-in with your email.

**Expected if it works:** Cloudflare asks for your email and a code, may ask you to approve, and
returns you to claude.ai with the connector shown as connected.

**If it fails**, send me the exact message, the reference starting `ofid_`, and how far it got:

- no Cloudflare page appeared;
- the Cloudflare page appeared, but you were not returned to claude.ai;
- you were returned, and then claude.ai showed an error.

"Rate limited" or "Connector couldn't be added" is not a result. Wait an hour and try once more.

## Step 5. Use it

In a new claude.ai chat with the connector on, ask: *Use the connector's add tool to add 1234 and
4321.*

**Expected if it works:** Claude shows a tool call and answers 5555. The tool call matters, not the
number, because Claude can add without a tool.

## Step 6. Use it from the phone

In the Claude app on your phone, start a new chat with the connector on and ask the same thing.

**Expected if it works:** the same tool call, with no new setup.

## Step 7. Try again later

Wait at least 30 minutes, then repeat step 6. Access tokens last 15 minutes by default, so this
shows whether claude.ai renews the sign-in by itself.

**Expected if it works:** the tool call succeeds without asking you to sign in again.

## Step 8. Check that others are kept out

In a private browser window, open the Worker's address and try to sign in with an email address
that is not in the policy.

**Expected:** you do not get in. Cloudflare may still say that a code was sent.

## What the results mean

| Result | What follows |
|---|---|
| Steps 3 to 8 all as expected | Use Access. Assumption 1 in ADR-024 is confirmed. |
| Step 4 or 5 fails | Use the fallback Worker. Your message and `ofid_` go into `bs-4xw.5`. |
| Step 7 asks you to sign in again | Access works, but renewal does not. You decide whether that is acceptable. |
| Step 8 lets the other address in | The policy is wrong. Turn the Worker off and tell me. |

A pass covers the sign-in only. The tunnel to your PC is checked later, in `bs-4xw.15`.

## Cleanup

Do this after I have confirmed the results.

1. claude.ai: remove the connector.
2. Zero Trust: delete the Access application for this Worker.
3. Cloudflare: delete the Worker.
4. GitHub: delete the repository the Deploy button created.

**Expected:** the command from step 1 no longer reaches the calculator.
