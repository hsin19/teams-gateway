# Spike findings

Personal Teams (teams.live.com) has no official API. Everything below is an unofficial interface worked out from the web client's traffic and an existing teams skill, and may change at any time.
The scripts are single files with PEP 723, `cd spike && uv run <script>.py`. Captured traffic and tokens are only kept in `spike/.local/` (gitignored).

## Login state

- A copy of the teams skill's Playwright profile (`~/.claude/teams/pw-profile`), opened headless with Chrome for Testing 156 and `--use-mock-keychain`, is signed in right away.
  Playwright encrypts cookies with a mock keychain on macOS, so they can only be decrypted with this parameter.
- Leaving out caches such as Cache / Code Cache / the Service Worker's CacheStorage when copying brings the profile from 1.2 GB down to less than 100 MB.

## Conclusion

**No browser is needed at run time.** The browser is only used at the first login, to get the login cookies of login.live.com. After that, getting tokens, reading, sending, and receiving pushes are all HTTP / WebSocket.

| Capability                                                | How                                                     | Script that verified it  |
| --------------------------------------------------------- | ------------------------------------------------------- | ------------------------ |
| Get a skypetoken                                          | Silent authorization with the login cookies (pure HTTP) | `http_refresh.py`        |
| Read chats / messages                                     | chatsvc REST                                            | `chats.py`, `members.py` |
| Send, create a group chat                                 | chatsvc REST                                            | `send.py`                |
| Send HTML, a quoted reply, a `clientmessageid` of its own | chatsvc REST                                            | `send_variants.py`       |
| Real-time events                                          | Trouter WebSocket + registrar                           | `trouter_client.py`      |

## Token (pure HTTP, `http_refresh.py`)

With only the login cookies of login.live.com, you can follow the web client's MSAL flow yourself:

1. `GET https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize`
   `client_id=4b3e8f46-56d3-427f-b1e2-d239b2ea6bca`, `redirect_uri=https://teams.live.com/v2/authv2`, `response_type=code`, `response_mode=fragment`,
   `prompt=none`, PKCE (S256), `scope=https://mtsvc.fl.teams.microsoft.com/teams.mt.readwrite openid profile offline_access`
   → 302 to `login.live.com/oauth20_authorize.srf` → 302 to `https://teams.live.com/v2/authv2#code=...` (no JS needed)
2. `POST .../consumers/oauth2/v2.0/token` (`grant_type=authorization_code` + `code_verifier`, with `Origin: https://teams.live.com`) → access + refresh token
3. At the same token endpoint, use `grant_type=refresh_token` to get a token for `https://auth.fl.teams.microsoft.com/teams.auth.readwrite`
4. `POST https://teams.live.com/api/auth/v2.0/authz/consumer` with `Authorization: Bearer <access token from step 3>`,
   `ms-teams-authz-type: ExplicitLogin`, `x-ms-client-type: web`, `claimschallengecapable: true`, and an empty body
   → `{"skypeToken":{"skypetoken","expiresIn":28799,"skypeid",...},"regionGtms":{...},...}`

Lifetimes:

| What                         | Lifetime                                                            | Notes                                                                                               |
| ---------------------------- | ------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------- |
| skypetoken                   | 8 hours                                                             | Run the four steps above again before it expires                                                    |
| SPA refresh token            | At most 24 hours from the login, not extended by renewing           | So do not rely on it; start from the silent authorization every time                                |
| login.live.com login cookies | `__Host-MSAAUTHP` about a year (this time it expires on 2027-11-15) | Store the Set-Cookie that comes back from the silent authorization, so that they keep being renewed |

Of the login cookies, only those of the two domains `login.live.com` / `login.microsoftonline.com` are needed; how to export them is in `http_refresh.py export`
(open the profile once and get them with CDP `Storage.getCookies`).

The web client also uses the refresh token cached by MSAL to get tokens for each service directly (`/9188040d-.../oauth2/v2.0/token`), but that token has the 24-hour limit and is no good for running long term.

## Reading

- List chats: `GET /api/chatsvc/consumer/v1/users/ME/conversations?view=msnp24Equivalent|supportsMessageProperties|supportsExtendedHistory&pageSize=500`
  **With only the token it returns just one-on-one chats.** It takes the headers that identify the web client (`x-ms-client-type: cdlworker`, `ms-ic3-product: tfl`, and so on, see `teams_api.headers`) to get group chats.
- Members: `GET /api/chatsvc/consumer/v1/threads/{id}?view=msnp24Equivalent` → `members[]`. The `threadProperties` in the chat list has no member count.
- Messages: `GET .../users/ME/conversations/{id}/messages?view=...&pageSize=200&startTime=0`; for the next page use the returned `_metadata.backwardLink`.
- Look up names by account (`profiles.py`): `POST /api/mt/beta/users/fetchShortProfile?...` with an array of MRIs as the body returns `value[]` (`mri`, `displayName`…).
  **It needs the Bearer token for MT plus `x-skypetoken`**; with only the skypetoken it is a 401. The MT token is the `access_token` from the authorization_code step when getting the skypetoken (about 8 hours).

## Sending (no browser needed)

- Create a group chat: `POST /api/chatsvc/consumer/v1/threads`, body `{"members":[{"id":"8:<skypeid>","role":"Admin"}],"properties":{"threadType":"chat","topic":"..."}}`
  → 201, with the new thread id in the `Location` header.
- Send a message: `POST .../users/ME/conversations/{id}/messages`, body `{"content","messagetype":"Text","contenttype":"text","clientmessageid","imdisplayname"}` → 201.
  The teams skill currently sends through the browser's DOM; over REST it would not need Chromium.
- The response to sending (2026-10-29, `send_variants.py`, and so below): body `{"OriginalArrivalTime":<id>}`, and `Location` ends in `/messages/<id>`.
  This id is the new message's Teams id, the same as in the push and when reading it back.
- `clientmessageid` is a string of digits the client gives: 16 digits (a Slack `ts` without its decimal point) are stored unchanged, and are the same in the push and when read back.
  Teams' own clients generate from 13 digits (a millisecond timestamp) to 19 (random), so the length does not tell who sent it.
  **Sending the same id twice makes two messages**: each has its own id and is pushed once, and the server does not deduplicate. The web client shows only one; other clients and programs that read the API see two.
- `RichText/Html`: `b`, `i`, `s`, `code`, `a`, `br`, `ul` / `ol`, `blockquote`, `pre`, and `table` are all displayed; the stored HTML only gains `\r\n` and `<tbody>`.
- Quoted reply (`messagetype: RichText/Html`): in front of the content, add
  `<blockquote itemscope="" itemtype="http://schema.skype.com/Reply" itemid="<quoted id>"><strong itemprop="mri" itemid="<author MRI>">name</strong><span itemprop="time" itemid="<quoted id>"></span><p itemprop="preview">preview</p></blockquote>`,
  and put the JSON string `[{"messageId":"<id>","sender":"<author MRI>","time":<id>}]` in `properties.qtdMsgs` (for `messageId` use the string as read; the server turns it into a number when it stores it).
  - With both: `qtdMsgs` comes back with `validationResult: "Valid"` added, and `properties` with `hasValidMsgReferences`. The server rewrites the blockquote from the original message:
    the author becomes `Display Name` and the preview becomes the original text (this is why the author names in Teams quotes cannot be trusted). Displayed as a normal reply.
  - Only the blockquote: stored as it is and displayed as a quote, but with an extra ⓘ beside it (apparently the original message cannot be validated).
  - Only `qtdMsgs`: also `Valid`, but the server does not add a blockquote, and it is displayed as an ordinary message.
- The id of the test chat `teams-gateway test` (nobody else in it) is in `spike/.local/state.json`; `48:notes` does not exist in personal Teams (404).

## Editing and deleting your own messages (2026-10-29, `edit_delete.py`)

- Edit: `PUT .../conversations/{id}/messages/{message id}` with the same body as sending (`content`, `messagetype`, `contenttype`) → 200 with an empty body, and **the new version is not returned**.
  `clientmessageid` and `imdisplayname` can be left out, and the original `clientmessageid` stays; `messagetype` can change from `Text` to `RichText/Html`.
  The id does not change; when read back, `version` and `properties.edittime` are the time of the edit.
- A quoted reply needs its quote again: with both the blockquote and `qtdMsgs` in the PUT, the quote stays (the server again rewrites the blockquote from the original message). With only new text, `qtdMsgs` disappears too, and it becomes an ordinary message.
- Delete: `DELETE .../messages/{message id}` → 200 with the body `null`. The result is the same with or without `?behavior=softDelete`: the content is emptied, `properties.deletetime` appears, and
  `skypeeditedid` becomes that message's `clientmessageid`. Deleting it again returns 200 too.
- Push: edits and deletions are both `resourceType: MessageUpdate`, and the `resource` is the same as when read back (`edittime` / `deletetime` are strings).
- Errors: a PUT on a deleted message → 403, `subCode: MessageAlreadyDeleted`; with an id that does not exist, PUT and DELETE are both 404, `subCode: MessageNotFound`.
  Whether other people's messages can be edited was not checked (there is nobody else in the test chat).

## OneDrive shared files (2026-11-21, `onedrive_capture.py`, `onedrive_anonymous.py`, `onedrive_download.py`)

- Attachments in personal Teams are in "Microsoft Teams Chat Files" on the sender's OneDrive. `properties.files[]` has `fileInfo.shareUrl` (`https://1drv.ms/…`),
  `fileInfo.shareId` (`u!` + the whole share URL in base64url, without padding `=`), and `objectUrl` (`my.microsoftpersonalcontent.com/personal/<cid>/Documents/…`).
- Pasted images are mostly uploaded to AMS as well, and `filePreview.previewUrl` has a value. But some (named `pasted-image-<UTC time>.png`) are only on OneDrive, and `previewUrl` is an empty string.
  To show such an image, the web client uses the same client id to exchange its refresh token for one with `https://graph.microsoft.com/Files.ReadWrite`
  and calls `GET graph.microsoft.com/v1.0/shares/{shareId}/driveItem/thumbnails/0/c960x540/content` (302 to `*-mediap.svc.ms`), so what you see in the chat is a 960×540 thumbnail.
- These shares are "anyone with the link can view", so the original can be fetched without an account, just like opening `1drv.ms` in a browser that is not signed in (recorded with `onedrive_anonymous.py`, verified with `onedrive_download.py`):
  1. `POST https://api-badgerp.svc.ms/v1.0/token`, body `{"appId":"073204aa-c1e0-4e66-a200-e5815a0aa93d"}` (the app id of OneDrive's web viewer) → `{token, expiryTimeUtc, authScheme: "Badger"}`.
  2. `POST https://my.microsoftpersonalcontent.com/_api/v2.0/shares/{shareId}/driveitem?$select=id,parentReference`
     with `Authorization: Badger <token>` and `Prefer: autoredeem` (redeems the share) → `id` and `parentReference.driveId`.
  3. `GET https://my.microsoftpersonalcontent.com/_api/v2.1/drives/{driveId}/items/{id}/content`, again with Badger → the original (an 800×992 PNG when tried).
     The `!` in the item id is also accepted encoded as `%21`.
- Calling `api.onedrive.com/v1.0/shares/{shareId}/…` or Graph directly without a token is always a 401: a 401 does not mean the share is not public. Only the Badger flow above tells.

## Real-time events (Trouter push, no browser needed)

`trouter_client.py` receives pushes with only the skypetoken, about 0.4 seconds after sending.

1. **Connect**: `wss://go.trouter.skype.com/v4/c?tc=<client info JSON>&timeout=40&epid=<self-generated UUID>&cor_id=<UUID>&con_num=<ms>_0`
   The protocol is text frames of an old socket.io (0.9):
   - `1::` connected → send `5:1+::{"name":"user.authenticate","args":[{"headers":{"X-Skypetoken":"..."}}]}`
   - Receive `5:N::{"name":"trouter.connected","args":[{"surl":"https://pub-...trouter.skype.com:3443/v4/f/<id>/", ...}]}`
   - On `trouter.message_loss`, answer `trouter.processed_message_loss` (same args)
   - Every 30–40 seconds send `5:N+::{"name":"ping"}` and receive `6:::N+["pong"]`
2. **Register for pushes**: `POST https://edge.skype.com/registrar/prod/v2/registrations` (`X-Skypetoken`), and **it takes two**:
   - `{"clientDescription":{"appId":"TeamsCDLWebWorker","templateKey":"TeamsCDLWebWorker_2.7","productContext":"TFL","platform":"chrome",...},"registrationId":"<epid>","transports":{"TROUTER":[{"path":"<surl>","ttl":3600}]}}` → 202
   - The GoldenGate double registration: `templateKey` `TeamsCDLWebWorker_2.3`, empty `productContext`, empty `languageId`, `registrationId` `<epid>_GG`, and `path` is the surl **without its trailing slash** → 202

   With only the first, **you only receive messages your own account sends** (sync across devices), and other people's messages are not pushed at all; with the second, other people's messages arrive in about 0.6 seconds
   (experiment of 2026-10-22: with several connections open at once, only the one with the `_GG` registration received a message from someone else).
   `ttl` is 3600 seconds, so register again every hour.

3. **Receive events**: `3:::{"id":N,"method":"POST","url":"/v4/f/<id>/messaging","headers":{...,"trouter-request":"..."},"body":"<JSON string>"}`
   body: `{"type":"EventMessage","resourceType":"NewMessage","resource":{"id","clientmessageid","content","messagetype","from","imdisplayname","to","threadtopic","composetime","conversationLink",...}}`
4. **Acknowledge**: `3:::{"id":N,"status":200,"headers":{"trouter-request":"<returned unchanged>","trouter-client":"{\"cd\":1}"},"body":""}`.

Notes:

- The web client's messaging runs in a Web Worker (`TeamsCDLWebWorker`). When recording traffic with CDP, attach to the worker with `Target.setAutoAttach` to see chatsvc and this Trouter.
  The main page's other one, `go.trouter.teams.microsoft.com` (template `SkypeSpacesWeb`), receives no message pushes (not even for messages you send).
  The worker's registrar body is recorded in the `post_for` rows of `worker_capture.jsonl` (not in the `postData` of `Network.requestWillBeSent`).
- Messages you send are pushed back too, and a subscriber has to tell them apart (`from` is yourself). **Checking the push only with messages you send is misleading**; it only counts with a message from someone else.
- Not needed: chatsvc's `PUT v1|v2/users/ME/endpoints/<epid>` (a subscription API that now returns 410 Gone), UPS presence reports,
  and `user.activity` on the socket. In the experiments, none of them affected whether other people's messages arrive.
- Community implementations to compare with: mautrix-teams (`pkg/msteams/trouter.go`; personal accounts also register `_2.6 TFL` + `_2.3 _GG`), purple-teams.
- When a push is missed (disconnect, `message_loss`), fill in with chatsvc's message API. Message ids are increasing timestamps and can serve as a cursor.
