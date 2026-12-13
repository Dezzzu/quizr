# Quizr

A Telegram bot that runs game sign-ups for a pub quiz team, replacing message reactions
with a roster the bot owns.

**This file is the working context**: vocabulary, the rules that must hold, and conventions.
Read it before designing anything — most of what follows was decided deliberately and is not
worth re-deriving.

**Everything except this file, `README.md` and `CONTRIBUTING.md` lives in `docs/`.** Code
comments name a doc without its path — `see STACK.md` means `docs/STACK.md`.

- **`docs/PLAN.md`** — the data model and the ordered milestones. **Start here.**
- **`docs/STACK.md`** — the chosen tools and versions, what is built here rather than taken
  from a library, and what was considered and rejected.
- **`docs/STYLE.md`** — how code here is written: error handling, interfaces, async, comments,
  tests, and the conventions agents most often diverge on.
- **`docs/VISION.md`** — the product description, roadmap and decision log.
- **`docs/DEPLOY.md`** — how the bot ships: the GitHub Actions pipeline, and the Coolify
  configuration it hands off to.
- **`docs/CALENDAR.md`** — the per-player `.ics` subscription feed: design and live
  implementation plan.
- **`CONTRIBUTING.md`** — the outward-facing version of the branch/PR rules below, plus what a
  useful bug report contains. Written for people, not agents.

## Start here

M1–M9 are built: the domain, persistence, the Telegram plumbing, the signup loop, the Board,
the scheduler, the captain flows and all three languages. **Once the EF entities exist they
are the source of truth** — `docs/PLAN.md`'s field tables are history, kept for the reasoning
rather than the schema.

Read this file and `docs/STYLE.md` first. `docs/PLAN.md` says what was built and in what
order; `docs/CALENDAR.md` is the work in progress.

## Commands

```bash
dotnet tool restore                              # first checkout
dotnet build
dotnet test                                      # both projects; or dotnet run --project <dir> for one
dotnet csharpier format .                        # or: dotnet csharpier check .
```

Tests run with **TUnit**, not xUnit — see `STACK.md`. TUnit runs tests within a class **in
parallel by default**; a test class that touches shared/global state (like
`SchedulerServiceTests`, whose `RunTickAsync` processes every team in the database, not just
the one it seeded) needs `[NotInParallel]`, and every seeded row still needs a chat/game id
unique to its own test, same as before.

## The rule everything else follows

**The database is the source of truth. Chat messages are generated views.**

Never store state in a Telegram message and never read state back out of one. Every button
press writes to the database; the bot then rewrites whatever messages that change affects.
This single arrangement is why a lost pin, a deleted post or a mis-tap costs nothing.

## Vocabulary

Use these words in code, comments and user-facing text. They come from how the team
actually talks about quiz nights.

| Term | Meaning |
| --- | --- |
| **Team** | One Telegram chat is one team. Owns its games, franchises, captains, timezone and language. A person may belong to several teams; calendars stay separate. |
| **Captain** | Chat admins by default, plus explicit grant/revoke. Can do anything a player can do, **on that player's behalf**. |
| **Franchise** | A recurring quiz brand (Квиз, плиз!, Мозгобойня). Carries default venue, capacity, price, and a **schedule**. |
| **Schedule** | A franchise's map from day of week to start time, e.g. `{ Mon–Fri: 19:00, Sat: 16:00, Sun: 16:00 }`. An absent day is one the franchise doesn't run. |
| **Game** | One quiz night: franchise, number or title, venue, start time, capacity, price, tags, notes. |
| **Announcement** | The bot's message for a single game, carrying the sign-up buttons. Rewritten on every change. |
| **Board** | The one pinned message per chat, listing upcoming games sorted by date. The *only* pinned message. |
| **Signup** | Someone holding a place in a game. Its creation timestamp determines queue order, permanently. |
| **Playing / Reserve** | The first `capacity` signups are playing; everyone after them is the reserve. Derived, never stored. |
| **Participation** | Written when a game finishes: one row per person, recording whether they played. Statistics read these; captains edit these. |
| **Member** | A person in the chat. |
| **Guest** | Brought by a member. Anonymous by default, optionally named. Occupies a seat and holds its own queue position. |
| **Team guest** | A guest with no owner. Must be named. Either a guest who stayed after their inviter dropped out, or one a captain added directly for someone not signed up themselves. |
| **Venue-assigned** | A stranger the organisers add to the team on the night. Recorded after the fact. |
| **Feed** | One person's games as a subscribable `.ics` calendar, generated on read. Per person, never per team, and it crosses every team they play for — the same reasoning as `/myschedule`. |
| **Calendar token** | The opaque random string in a feed's URL. It *is* the credential: a calendar client cannot do interactive auth, so whoever holds the URL is the subscriber. Never logged, replaceable, revocable. |

## Invariants

Breaking one of these is a bug, not a preference.

1. **Queue order is `created_at`, ascending.** Never renumber, never reorder.
2. **Playing vs reserve is derived, never stored — and derived in C#, not SQL.** A signup
   records who, which game and when. Rendering any message loads the whole ordered roster
   anyway, so the split is `Take(capacity)` / `Skip(capacity)` over that list. This is what
   makes the last seat safe: two people tapping at the same moment simply get two
   timestamps, and the ordering settles it. Don't add a status column that duplicates the
   split, and don't push it into a window function — in memory it stays unit-testable with
   no database at all.
3. **Dropping out cancels the signup entirely.** Re-registering creates a new signup with a
   new timestamp, at the back of the queue — often the reserve. This is intended.
4. **Guests occupy seats** and hold their own queue position. There is no limit on how many
   a member may bring; the team is trusted to be fair.
5. **A guest whose inviter drops may stay only if named.** Otherwise they are cancelled with
   the inviter. An ownerless anonymous guest is a person nobody can identify at the door.
6. **Reserve promotion is automatic**, notifies the promoted person, and holds the seat
   indefinitely. No timers. If they go quiet, a captain removes them by hand.
7. **Nothing is ever deleted.** Cancellation is a state change. The audit trail is what makes
   queue disputes answerable. There are two deliberate exceptions, both deleting rows derived
   from a state that no longer holds: reopening a game (invariant 11), and re-arming reminders
   when a game moves (see Conventions).
8. **A game lasts 3 hours, and auto-finishes at the end of them.** One number, in
   `GameExtensions`, behind `game.EndsAt` — the scheduler's auto-finish and the calendar feed's
   event duration both read it, so they cannot drift apart. Captains can finish a game early
   with an explicit button. Until it ends it is live and players can still self-serve.
9. **A finished game counts as played unless declined.** The ordinary case requires zero
   input.
10. **Finishing a game materialises participation.** Until then the roster is derived from
    signup order. At finish, write one participation row per person — played or didn't.
    Statistics read those rows, never the signups.
11. **Captains can edit a roster forever**, including long after the game. Before a game
    finishes that means the signups; afterwards it means the participation rows, and the
    signups become immutable history. That split is what lets a captain record "Лена played
    instead of Костя" without falsifying a timestamp, and it stops a later capacity change
    silently rewriting what already happened.
    **A finish or a decline made by hand can be reopened until the game's time has passed**
    — `now < game.EndsAt`, the same three hours. Past that the scheduler would only finish it
    again, with nobody to credit, so there is nothing live to reopen into; and since the
    scheduler never finishes early, this is by construction only ever undoing a captain's
    tap. Reopening restores the signups untouched (neither finish nor decline alters them)
    and **deletes the participation rows the finish wrote** — one of invariant 7's two
    deliberate exceptions, because those rows are a materialisation of signups that still exist,
    and the next finish writes them afresh. The reopen itself is audited.
12. **Only the Board is pinned.** The bot verifies the pin and restores it silently, reposting
    from the database if the message is gone.
13. **Captain actions that change another player's state are recorded in `AuditEntry`** —
    registering or dropping someone on their behalf, declining, finishing or reopening a
    game, granting or revoking captaincy, editing a finished game's participation (played, or
    adding a venue-assigned player), adding a team guest or removing any guest on someone's
    behalf.
    `ActorPlayerId` is the captain; null means the system did it (the scheduler's auto-finish).
    Ordinary self-service already carries its own actor via a signup's own fields; this is for
    the actions that don't.

## Telegram constraints to design around

- **A bot cannot message anyone who has not started it.** The group chat, with mentions, is
  the default notification channel. Do not design a flow that assumes DMs work.
- The bot **must be a chat admin** to pin and to see messages that aren't commands.
- **~20 messages per minute per group.** Debounce message edits; batch reminders into one
  message rather than one per person.
- **`allowed_updates` must be set explicitly.** Telegram excludes `chat_member`,
  `message_reaction` and `message_reaction_count` unless you list them, and the failure is
  silent — the bot simply never hears about them. Request `message`, `callback_query`,
  `my_chat_member` and `chat_member`. Note the asymmetry: `my_chat_member` (the bot's own
  status changing) arrives by default, `chat_member` (anyone else's) does not, so testing one
  tells you nothing about the other. Receiving `chat_member` also requires the bot to be an
  administrator, which it already must be in order to pin.
- **An ephemeral message can silently fail to appear, so never make one the only way to
  finish something.** The Bot API calls delivery best-effort, and Telegram Android drops one
  sent while its receiver is scrolled far up the chat — exactly where a tap on an older
  announcement comes from (issue #23). A notice nobody saw costs nothing; a confirmation
  nobody saw strands them. Confirm with a second tap on the same button instead
  (`TapConfirmationService`): the answer to a callback query shows wherever the person is.
- **Callback data is capped at 64 bytes.** Use a compact scheme (`j:142`, `g:142`, `d:142`),
  never serialized JSON.
- **Send with HTML parse mode, not MarkdownV2.** MarkdownV2 requires escaping
  ``_*[]()~`>#+-=|{}.!`` and it will eventually break on somebody's name. HTML needs three
  escapes.
- `web_app` inline buttons are **private-chat only**. In groups, use a direct app link
  (`t.me/quizr_team_bot/<app>?startapp=<id>`) as a normal URL button. Phase 2 concern.
- Deep-link payloads are ≤64 chars from `A-Za-z0-9_-` and are **user-editable**. They carry an
  id, never data, and permission is always checked server-side.
- **A basic group upgrading to a supergroup permanently changes its chat id.** Telegram
  starts every new group as a basic group (no `t.me/c/...` message-link scheme at all — see
  `BoardRenderer`), and either auto-upgrades it or the owner does so explicitly. Once that
  happens, every send against the old id fails with `400: group chat was upgraded to a
  supergroup chat` forever, and incoming updates arrive tagged with the new id, so a team
  keyed on the old one silently stops being found. `TeamChatMigration` handles both triggers —
  proactively from the migrate notice (a `Message` with no text, otherwise indistinguishable
  from noise), reactively from the API error's own `MigrateToChatId` — and retires rather than
  overwrites when `TeamBootstrapService`'s own `my_chat_member` handler already bootstrapped a
  second team for the new id first. It also moves any `DialogState` a captain had active at
  the exact moment of migration onto the new chat id (otherwise unreachable the moment the
  next reply arrives) and records the old id on `Team.OldChatId`, since a straggling update
  already in flight when the upgrade completed can still arrive tagged with it. Every "find
  the team for this chat id" query goes through `TeamLookup.ByChatId`, which matches either
  id, rather than repeating `|| t.OldChatId == chatId` at each call site.

## The HTTP surface

The bot gained exactly one inbound route, for the per-player calendar feed
(`docs/CALENDAR.md`). Everything else about it still dials outward.

- **`GET`/`HEAD /api/cal/feed.ics?t=<token>`** — the calendar feed. Read-only, touches no
  Telegram API, and not mapped at all unless `QUIZR_PUBLIC_URL` is set, so a local run and a
  deployment with no domain behave exactly as they did before it existed.
- **`GET /health/live` and `GET /health/ready`** — always mapped, since whether the bot is
  healthy is worth asking on a deployment serving no feed. Liveness runs no checks and is
  exempt from rate limiting; readiness asks whether Postgres is reachable and the scheduler is
  still ticking. Bodies are the bare status word: they are unauthenticated, so which component
  is unhappy stays in the logs. See `docs/HEALTH.md`, and note that having them does **not**
  mean Coolify may be pointed at one — see below.
- **The token is a credential**, and the only one: a calendar client cannot perform interactive
  auth, so whoever holds the URL is the subscriber. It must never reach a log, and **that is
  why it is a query parameter rather than a path segment**. Every log record written during a
  request carries `RequestPath` in its scope, and `IncludeScopes` ships scopes to Seq — so a
  token in the path leaks the moment *anything* logs, including this endpoint's own error
  handler. The scope does not carry the query string. `Microsoft.AspNetCore` is filtered to
  Warning as well, since its request logging prints the full URL, query included.
- **Never move it back into the path**, and think before logging the request URL anywhere.
- **Every failure is a bare `404`** — malformed, unknown and revoked are deliberately
  indistinguishable. No `401`, no `403`: a challenge teaches a scanner the path is real, and no
  calendar client could answer one.
- **A Coolify health check is configured, at `/health/ready`** — safe because `BotInstanceLock`
  makes a second container harmless rather than merely prevented. It used to be forbidden; if
  you find a comment saying so, it predates `docs/HEALTH.md`. What must stay true is the thing
  underneath: exactly one process polls Telegram, enforced by the advisory lock rather than by
  hoping two containers never overlap.

## Time

Native BCL types throughout.

| Concept | Type | Postgres |
| --- | --- | --- |
| A game's actual start | `DateTimeOffset` | `timestamptz` |
| Franchise schedule times | `TimeOnly` | `time` |
| The date a captain picks | `DateOnly` | `date` |
| Team timezone | IANA id string + `TimeZoneInfo` | `text` |
| Clock | `TimeProvider` / `FakeTimeProvider` in tests | — |

- **All conversions live behind a `TeamTime` service.** `ConvertTime`, `GetUtcOffset` and
  local-date arithmetic appear in exactly one file, with tests. Nowhere else.
- **A game's start is computed fresh** from picked date + schedule time + team zone, never
  derived from another game's instant. There is no date arithmetic in this domain, which is
  what makes native types safe here.
- **Store the computed instant**, not the local date and time. The scheduler needs an instant.
- **Store the team's IANA id, never an offset.** An offset isn't a timezone, and Postgres
  discards it anyway.
- `tzdata` must be present in the container image, and the image rebuilt periodically.
  `TimeZoneInfo` reads the operating system's timezone database, so a stale image produces
  wrong offsets after a country changes its DST rules — silently, with no error.

## Localization

**First-class from v1: English, Russian, German.** Translations may be AI-generated.

- **Locale is a parameter, never ambient.** Resolve it at the boundary, then bind it:
  `IStrings.For(locale)` returns an `IStringsFor`, and render functions take `IStringsFor`.
  A single operation routinely renders in two locales — rewriting a group post in the team's
  language while DMing a promoted player in theirs — so an ambient "current culture" is the
  wrong model and would produce silent, hard-to-see bugs.
- **Group messages use the team's language; DMs and the app use the person's own.**
- **Resolution order:** explicit user choice → Telegram `language_code` → team default →
  English.
- **Never concatenate user-visible text.** One template per sentence, with placeholders, or
  Russian word order will break in ways English never reveals.
- **A button label must fit its row, and lead with what tells it apart.** Telegram divides a
  row's width evenly between its buttons and clips the tail with `…`, so a label sharing a row
  has about half the room a full-width one does — budget roughly 16 and 26 characters,
  counting an emoji as two. Two labels in the same keyboard have to differ *before* the clip:
  `Управление игроками` and `Управление гостями` both arrive as `Управление…`, and
  `🏁 Завершить сейчас` arrives as `🏁 Завершить`, which reads like the close button under it.
  Anything interpolated — a name, a current setting — goes last, since it is the part no
  budget can cover. `StringsTests` enforces the widths against a hand-maintained list of which
  buttons share a row; a button moved to a row of its own has to leave that list.
- **Test key parity** — every key present in every locale file.
- **Snapshot-test plural templates** at 1, 2, 5, 21 and 111. SmartFormat's plural forms are
  positional, so a wrong form order is otherwise undetectable — this is the check that
  catches a bad machine translation.

## Conventions

- **All configuration comes from environment variables** — bot token, connection string,
  log level. No hardcoded paths, no per-environment `appsettings` files to edit.
- **The bot token never enters the repo.** Use .NET user secrets locally, `QUIZR_BOT_TOKEN`
  and `QUIZR_DB` in deployment.
- **Log to stdout**, and **always with structured message templates**:
  `LogInformation("Promoted {UserId} to game {GameId}", userId, gameId)` — never an
  interpolated string. Adding an aggregator later is then a composition-root change instead
  of a rewrite of every call site.
- **Open a logging scope per update** carrying update id, chat id and user id.
- **On an unhandled exception, message a private channel.** Logs say what happened; this
  says it now.
- **Store enums as `int` or `text` through an EF conversion**, not as native Postgres enums.
  Native enums need `ALTER TYPE` to gain a value and EF's migration support for them is
  awkward. Game states will gain members.
- **Record every notification you send; don't reach for a lock.** A promotion ping is worked
  out by diffing the roster before and after a change, so two near-simultaneous changes can
  both conclude the same person moved up, and a crash mid-send can repeat the message on
  restart. One mechanism solves both: a notifications table keyed `(signup_id, kind)` with a
  unique constraint, written in the same transaction as the change that caused it. A
  duplicate becomes a rejected insert rather than a second message. **There are no locks over
  domain state** — if you find yourself wanting one, the derived-state rule is being broken
  somewhere. The one lock in the system is not over domain state at all: `BotInstanceLock`
  takes a Postgres advisory lock to decide which container polls Telegram and runs the
  scheduler, because "which process is in charge" is a question no amount of derived state can
  answer. See `docs/HEALTH.md`.
- **A reminder goes out only while its slot is open, and a moved game re-arms its reminders.**
  Each slot in `ReminderSlots` has a due time and a closing time: evening-before closes when the
  morning-of slot opens, the other two at kickoff. Without the closing time, a game created or
  moved late got "…is tomorrow" on the day itself. A slot's reminder also only goes to signups
  **created before its due time** — someone who joins after it already knows, and would get it
  straight back. It is the signup's age, not its position: a reserve promoted after the slot
  signed up before it, and is still reminded. When a captain moves a game, `GameService`
  deletes that game's reminder rows for every slot whose new due time is still ahead, in the
  same save as the move, so they fire again for the new time. That is the second deliberate
  deletion (invariant 7): those rows record what was sent for a time the game no longer has.
  The move notice itself (`GameMoveNotifier`) is **not** recorded: the `(signup_id, kind)` key
  would silence the second move of a game, and each notice follows from exactly one captain edit
  rather than from a diff two racing changes could both work out.
- **A notification that belongs to a game rather than a signup is claimed on the game row.**
  The registration reminder is about the game, so there is no `signup_id` to key a notifications
  row on. `RegistrationReminderService` takes a conditional `UPDATE ... WHERE
  RegistrationReminderSentAt IS NULL` before sending — of two racing ticks one updates a row and
  the other none — and gives the claim back if the group post fails. It is still not a lock over
  domain state: nothing waits on it.
- **Record captain actions that affect someone else in `AuditEntry`, in the same transaction
  as the change** — a small, fixed set of actions (declining or finishing a game, granting or
  revoking captaincy, registering or dropping someone on their behalf, editing a finished
  game's participation), not a general-purpose event log. Unlike the notifications table,
  there's no uniqueness constraint to enforce, so the write just rides along in the caller's
  own `SaveChangesAsync`.
- **Don't bump a calendar version by hand.** `CalendarVersionInterceptor` watches the change
  tracker on every `SaveChanges` and bumps `Player.CalendarVersion` for whoever a change
  affects, plus `Game.Revision`/`RevisedAt` when the change is to a field the feed renders. A
  new service method that saves a signup, a game or a participation needs nothing added. What
  it *does* need, if it adds a **new column the feed renders**, is that column's name in the
  interceptor's `FeedVisibleGameProperties` — that list is the one thing there that a new
  field can fall out of. See `docs/CALENDAR.md`.
- **`main` is protected: nothing is pushed to it directly, by anyone.** Work goes on a branch
  and reaches `main` through a pull request whose `build` check has passed. The rule applies to
  the repository owner too, so a red CI genuinely blocks everything — which is the point, and
  also the thing to remember when CI itself is what's broken.
- **Open the pull request and stop there.** Merging is the owner's call, not an agent's: a merge
  to `main` deploys to the live bot (`DEPLOY.md`), so it's the last point at which a human sees
  the change before players do.
- Bot handle: **@quizr_team_bot**. Display name: **Quizr**.

## Out of scope — do not build

Parked deliberately. If a change seems to need one of these, raise it rather than adding it.

- Money or debt tracking. Price is a display field; money is settled at the venue.
- Lineup building, player strengths, team balancing. Capacity is a venue limit and the rule
  is first come, first served.
- Photos, a memory wall.
- DMs as the primary notification channel.
- Badges and full data export — parked rather than rejected; see `VISION.md`.
