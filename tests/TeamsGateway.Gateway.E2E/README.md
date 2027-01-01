# TeamsGateway.Gateway.E2E

A live canary against a **gateway that is really running**, with a real account. It checks that a change in Teams has not broken how we talk to it. It is a black box that only uses HTTP and touches nothing inside the gateway, so the same tests can run against a local gateway or a deployed one.

## Running

Environment variables configure it. Without `GATEWAY_API_KEY` every test that calls the gateway is skipped (a plain `dotnet test` does not run them by accident), and only the version parsing tests, which need no connection, are left.

| Environment variable | Default                 | Description                                                                                                                                                                                          |
| -------------------- | ----------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GATEWAY_API_KEY`    | (none)                  | The gateway's API key (`Bearer`). **Not set = skip**                                                                                                                                                 |
| `GATEWAY_BASE_URL`   | `http://localhost:5199` | Which gateway to call. Locally use the default; CI points it at the deployment                                                                                                                       |
| `TEAMS_E2E_CHAT`     | An empty test chat      | The chat for the send round trip. By default a chat with nobody else in it, so that no real chat is disturbed. Subscribe to it on the gateway first (`PUT /admin/subscriptions`), or no push arrives |

```
GATEWAY_API_KEY=tgw_xxx dotnet test --project tests/TeamsGateway.Gateway.E2E/TeamsGateway.Gateway.E2E.csproj
```

## What it checks

- **List chats**: success implies that the skypetoken exchange works (chatsvc can be reached), that the read path works, and that the response still deserializes into `TeamsGateway.Contracts` (if Teams changes its schema, it blows up here).
- **Push + send → read back**: first connects to `/v1/events` (SSE), sends a message with a unique marker to the test chat, has to receive it over SSE within 10 seconds, and then reads the same message back from Teams. Polling leaves new messages of the last 10 seconds to Trouter, so what arrives in that time was pushed by Trouter. If Trouter is broken and only polling fills in, this fails.
- **Optional fields when sending** (ADR 0012): first sends an `html` message with a 16-digit `clientMessageId` of its own, then a reply that quotes it with `replyToId`. The `messageId` in the response is the id of the message that is pushed back, `clientMessageId` comes back unchanged in the push and when read, the HTML tags are still there, and Teams validates the quoted reply's `qtdMsgs` as `Valid` (really treated as a reply). Each run sends two more messages to the test chat.
- **Edit and delete its own messages** (ADR 0013): sends a message, then changes it with `PUT`: what is pushed back is an edit with the same id, and `clientMessageId` is still there. When a quoted reply is edited with `replyToId` again, the quote is still there and still `Valid`. Both are then `DELETE`d, and what is pushed back is a deletion. Editing a deleted one is 409, one that does not exist is 404. Each run sends two more messages to the test chat and deletes them at the end.

## Writing a new E2E test

Whether a test runs is written in its attributes, so the test itself shows it:

```csharp
[LiveFact]                                  // skipped without GATEWAY_API_KEY
[LiveFact, MinGatewayVersion("0.7.0")]      // also skipped when the target gateway's /version is older than 0.7.0
```

- `[LiveFact]` replaces `[Fact]`: use it for everything that calls a real gateway and sends messages in Teams, so that a plain `dotnet test` does not do so by accident.
- `[MinGatewayVersion("<version>")]` is for new features: when a feature is merged but not deployed yet, the daily canary does not go red because the old version lacks it. A local build (`0.0.0-dev+…`) always runs. A version that cannot be read (no connection, not understood) runs too, so that the real error shows. If the released version turns out lower than the threshold, remember to change the threshold to the version that was actually released.

Assertions about shape share the wire DTOs in `packages/TeamsGateway.Contracts`: the contract has a single source of truth, so a real change in Teams is sure to be seen.

## Schedule

`.github/workflows/canary.yml` runs against the deployment once a day; its settings and secrets are in the [workflow README](../../.github/workflows/README.md#canary). The canary calls **our own gateway**, and there are no Teams cookies on the runner (they stay on the gateway's host). It only alerts on failure.
