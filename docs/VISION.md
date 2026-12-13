# Quizr — idea, vision and plans

Status: **the bot is built** — M1-M9, plus the per-player calendar feed. The mini app is
phase 2 and not started.

---

## The idea

A fifty-person pub quiz team lives in one Telegram chat. The captain registers the team for
a quiz, posts a message with the date, place and time, and everyone who wants to play leaves
a reaction. That reaction history is the roster: who's coming, who registered first when more
people want in than there are seats.

Quizr replaces that with a bot that owns the roster, and turns the chat messages into views
generated from it.

## The problems it exists to solve

1. Telegram loses pinned messages, and they have to be found and re-pinned by hand.
2. People forget they registered, so someone has to remind them manually.
3. Bringing a friend is tracked by hand.
4. A reaction removed by accident drops someone out of the queue silently.
5. Pinned messages have to be manually kept up to date.
6. Registration for different franchises opens at different times, so games never appear in
   date order.

## The shift

Every one of those follows from a single property: **a reaction is an event with no memory.**
No trustworthy ordering, no capacity, no way to express a guest, no way to remind anyone, and
it lives on a message Telegram can lose.

So the state moves off the message and into a database the bot owns. Both chat messages become
generated views, rewritten whenever the roster changes. Nothing of value lives in a message any
more, which is what makes a lost pin or a deleted post cost nothing.

```
Player taps a button  ─┐
                       ├─►  Bot  ─►  Roster (source of truth)  ─┬─►  Announcement post
Captain edits anything ─┘                                       └─►  Pinned Board
```

---

## How it works in the chat

Two kinds of bot message. That's the whole surface.

### The announcement — one per game

Posted when the captain creates the game. Buttons instead of reactions, and the body is
rewritten by the bot on every change, so what's on screen is always the real roster.

```
Квиз, плиз! #142
Thu 4 Sep, 19:30 · Пивная станция · 500 ₽ · music

Playing — 18/18
  1. Дмитрий              10. Саша
  2. Аня                  11. Марина
  3. гость Ани  (+1)      12. Миша  (guest of Марина)
  4. Костя                13. Игорь
  …

Reserve
 19. Лена                 20. Паша  (+1)

[ ✅ I'm in ]  [ ➕ Bring a friend ]  [ ❌ Can't make it ]
```

Queue positions are shown publicly on purpose: it ends every argument about who was first,
and it makes an accidental drop-out visible to the person who caused it.

### The Board — one per chat, pinned

Every upcoming game, always sorted by date, whatever order registration happened to open in.
The bot keeps it pinned and restores the pin silently when Telegram loses it. Each row links
to that game's announcement, which is what makes a three-week-old post findable.

```
Upcoming games

Thu  4 Sep   Квиз, плиз! #142      · Пивная станция            18/18 · 2 res.
Sat  6 Sep   Мозгобойня #88        · Бар Гагарин               11/16
Thu 11 Sep   Квиз, плиз! #143      · Пивная станция             4/18
Fri 19 Sep   Эйнштейн Party #31    · Дорогая, я перезвоню       7/24
```

Only the Board is pinned. Pinning every game post gives Telegram more things to lose, and
pins are ordered by when a message was *sent* — which is precisely problem 6.

---

## Concepts

**Team.** One Telegram chat is one team. It owns its games, franchises, timezone and captains.
A person can belong to several teams — useful if someone moves city — and each team's calendar
stays separate.

**Captain.** Chat admins are captains by default, with explicit grant and revoke on top.
A captain can do anything a player can do, on that player's behalf: register them, drop them,
name their guest, correct whether they played. That one rule removes a whole category of
edge cases.

**Franchise.** A real entity, not a text label: name, default venue, default capacity, default
price, and a **schedule** — a map from day of week to start time, like `Mon–Fri 19:00,
Sat–Sun 16:00`. A day that isn't in the map is a day that franchise doesn't run.

That one map does three jobs. It prefills the time once a date is picked, it suggests the
next sensible date, and it lets the bot say "that's a Monday, this one usually runs
Thursdays" — advisory, never blocking, because public holidays and one-off events happen.
Everything it fills in stays editable before the game is posted.

So creating a game is: pick the franchise, pick a date, confirm. No dependency on a previous
game existing, so the first game of a new franchise works exactly like the hundredth. The
franchise also answers "who turns up for which brand" for free.

**Game.** Franchise, number or title, venue, date and time, capacity, price, optional tags,
free-text notes. Every field stays editable after posting. Money is displayed, never tracked —
it's settled at the venue.

**Seats and the queue.** Capacity is a venue restriction on team size, so the rule is simply
first come, first served. Everyone gets a timestamp; the first *capacity* entries are playing
and the rest form the reserve. When someone drops, the first reserve is promoted automatically,
notified, and the seat is held for them indefinitely — if they never respond, a captain removes
them by hand.

Dropping out removes you completely. Adding yourself back gives a fresh timestamp at the end
of the queue, often the reserve. That's intended, and it doubles as a way for someone unsure
about a game to step aside without blocking a seat.

**Four kinds of participant.**

- **Members** — people in the chat.
- **Guests** — brought by a member, anonymous by default with an optional name, no limit on
  how many. A guest occupies a seat and holds their own queue position; the team is trusted
  to be fair about it.
- **Team guests** — when a member drops, they choose whether their guests drop with them or
  stay. A guest who stays becomes the team's, with no owner. Only *named* guests may stay,
  because an ownerless anonymous +1 is a person nobody can identify at the door.
- **Venue-assigned players** — strangers the organisers occasionally add to the team on the
  night, recorded after the fact on the same screen used to edit who played.

A guest who keeps coming gets added to the chat and becomes a member. That's a social step,
not a feature.

---

## Game lifecycle

```
        ┌──────────────────────┐
        │ Full                 │   reserve queue forms
        │ reserve queue forms  │
        └──────────┬───────────┘
      last seat ▲  │ ▼ no reserve left
         taken  │  │
        ┌───────┴──┴───────────┐    start   ┌──────────────┐  Finish tapped  ┌──────────────┐
        │ Open                 │───────────►│ In progress  │──── or 3 h ────►│ Finished     │
        │ join or drop freely  │    time    │ 3-hour grace │                 │ counted as   │
        └──────────┬───────────┘            │ still live   │                 │ played       │
                   │                        └──────────────┘                 └──────────────┘
    captain declines│
                   ▼
        ┌──────────────────────┐
        │ Declined             │
        │ archived, not counted│
        └──────────────────────┘
```

A game finishes itself three hours after kickoff and assumes everyone showed up, so the
ordinary case needs no input at all. The captain's post-game screen exists only to mark
someone absent, add a venue-assigned player, or decline the game entirely. A finished game
keeps its roster editable by captains forever.

A Finish or Decline tapped by mistake is undone with *Reopen*, behind the same Manage button,
for as long as the game's three hours are still running. After that the auto-finish would
only land again on the next tick, so the option disappears.

---

## How the six problems are answered

| Problem | Answer |
| --- | --- |
| Lost pins | Exactly one pinned message per chat. The bot verifies the pin and restores it silently, reposting from the database if the message is gone. |
| Manual reminders | The bot knows the date and the roster, so it reminds registered players before each game, and lets a captain nudge a chosen subset in one tap. |
| Tracking guests | A **Bring a friend** button. Guests take real seats with real queue positions, can be named, and survive their inviter dropping out. |
| Accidental un-registration | Buttons aren't toggles — **I'm in** pressed twice keeps you in. Leaving takes a confirmation. Positions are public, so a slip is visible, and every action is logged regardless. |
| Keeping pins current | Stops being a task. Board and announcements are generated from the roster and cannot drift from reality. |
| Games out of date order | The Board sorts by game date, always — independent of when each franchise opened registration. |

---

## Roadmap

### Phase 1 — the bot

Everything runs in the team chat. Announcement posts with buttons, the pinned Board, the
queue, guests, reminders — with tagged games standing in for a browsable archive, findable
through Telegram's own hashtag search. Because the bot long-polls, **nothing has to connect to
it for it to work**: it dials out to Telegram and talks to its database.

The one exception, added late in phase 1 rather than waiting for the app, is the per-player
calendar subscription — a single read-only URL a phone calendar fetches. That is what a
calendar client *is*, so it cannot be anything but inbound, and it brought a domain and TLS
with it. Nothing else about the bot changed, and the feed is off entirely until a public URL
is configured.

### Phase 2 — the mini app

A second view onto the same data, added once the bot has been used in anger. The captain's
game-creation UI moves first, because that is where the friction is — even a short dialogue
is clumsy compared to a form, and it's the most frequent organiser task. Then the browsable
archive, the calendar view, personal history. The phone-calendar subscription feed was on this
list and has already shipped — it needed none of the app.

### Phase 3 — open the app up

Read-mostly views for everyone: my upcoming games, my history, the full calendar.

**The rule that keeps this honest:** the app never becomes required for playing. Anyone who
only ever taps one button in the group chat stays a first-class member of the team.

---

## Feature status

**Bot v1** — the thing worth building first.

- Button sign-up with a recorded timestamp
- Capacity and a reserve queue; games marked full
- Automatic promotion from the reserve, seat held
- Queue positions visible to everyone
- Guests — unlimited, occupying seats, optionally named
- Team guests when the inviter drops (named only)
- Captains act on anyone's behalf
- Explicit captain grant and revoke
- Every captain action that affects someone else recorded in an audit log
- Announcement post, rewritten on every change
- Pinned Board, date-ordered, self-repinning
- Franchises with defaults and a per-weekday schedule; create a game by picking a date
- Per-team timezone, set by the captain
- Multiple teams, one per chat — in the data model from day one, UI later
- Auto-finish three hours after kickoff, plus an explicit Finish button
- Add venue-assigned players who were never registered
- Decline a game the team chose not to play
- Game tags (music, detective, …) — the interim way to find past games in chat history, as a
  real Telegram hashtag, until the mini app's browsable archive lands
- Reminders before a game — three slots (the evening before, the morning of, shortly before
  kickoff), each **opt-in and off by default**, each independently set to arrive in the group
  chat or as a private message. Only people signed up to that game are reminded, and a
  separate switch decides whether reminders continue while you're on the reserve. A reminder
  whose time had already passed when you signed up is skipped: you already know
- Reserve promotion ping
- **Moving a game** — a captain can change a game's date or start time in `/editgame`, and
  everyone stays signed up in the same order. **Everyone signed up is told, whatever their
  reminder settings**: by a private message naming the team and linking to the announcement if
  they chose private messages for any reminder and have started the bot, and otherwise tagged in
  one group message sent as a reply to the announcement
- **`/mycalendar`** — a private `.ics` subscription link, so the games you're signed up to
  appear in Google or Apple Calendar and stay current. One link per person covering every team
  they play for, replaceable and revocable, and the link is the only credential — so it is
  handed over privately and never appears in a group. Reserve places show as tentative and
  don't book the evening. The chat stays the channel for last-minute changes, because a
  subscribed calendar refreshes every 8-24 hours on Google and hourly on Apple
- **`/myschedule`** — your own upcoming games, with the venue and whether you're playing or
  on the reserve. In the team chat it answers for that team and only you can see it; in a DM
  it merges every team you play for into one date-ordered list, since a person in two teams
  still only has one Friday evening. The team calendars themselves stay separate
- **Same-day heads-up** — joining a game when you already hold a seat in another one that
  evening still goes through, but you alone get a private note listing the other games, in the
  `/myschedule` format, with any game from another team's chat marked as such — the one clash
  this chat's Board can never show
- **Registration reminder** — when a game's roster reaches its threshold (four by default;
  guests count, since they take seats), the captains who opted in are asked to register the team
  at the venue, with a button to say it's done. It is **opt-in and captains-only**, a fourth
  slot in `/myreminders` with the same three choices as the others: off, a message in the team
  chat tagging them, or a DM that names the team. Captains are the explicit grants plus the chat's
  admins, checked when it is sent. Sent once per game, never after kickoff, and not at all once
  any captain has tapped the button. Nobody opted in means nothing is sent and nothing is spent,
  so a captain who opts in later is still asked about a game that is already full. A captain
  can also mark the team registered, or take the mark back, from the game's Manage panel — the
  way to fix a mistaken tap. The threshold is a per-franchise default copied onto each game, and
  editable on the game; it is shown only in edit mode, never on the announcement
- **Nudge** — anyone signed up can ping the players who haven't arrived yet, in the team
  chat, so the replies land where everyone waiting can see them. Mandatory rather than
  opt-in, with a per-game cooldown
- **English, Russian and German** — group posts in the team's language, private messages in
  each person's own

**Later** — wanted, not yet.

- Captain-authored announcement templates — a team's own wording, from a fixed set of
  placeholders, validated when saved
- Results — score and placement
- Statistics, captains only at first, opened up once it's clear which numbers are corrosive
- Captain's game-creation UI (first thing to build in the app)
- Archive, browsable by everyone — hashtagged tags are the phase 1 stand-in
- Calendar view in the app — all games, or only mine. The *subscription feed* has shipped;
  this is the browsable view of the same thing
- Personal history for players

**Parked** — not rejected, just not now.

- Badges and milestones
- Full data export

**Ruled out.**

- Money and debt tracking — settled at the venue; price is just a field
- Lineup building and player strengths — capacity is a venue limit, not a selection problem
- Photos and a memory wall
- DMs as the main notification channel

---

## Decisions already made

Recorded so they don't get re-argued.

| Decision | Why |
| --- | --- |
| Chat first, app later | No overcommitment. The bot is the product; the app is a second view added once the bot has been used in anger. |
| Buttons, not reactions | Reactions can't express a guest, can't be trusted for ordering, and are one careless tap from losing your place. |
| Only the Board is pinned | One pin to defend, and the only view that can be date-ordered independently of when messages were sent. |
| Games are posted immediately on creation | No drafts, no scheduled publishing. The captain posting the announcement *is* the registration-open alarm — that mechanism already works. |
| First come, first served | Capacity is a venue restriction on team size, not a selection problem. Nobody picks who plays. |
| Guests are unlimited and take seats | The team is trusted to be fair rather than rate-limited by software. |
| Guests are anonymous unless named | Naming is optional friction — but a guest who outlives their inviter must be named, or they drop. |
| Frequent guests get added to the chat | Guest records are per-game. Someone who keeps coming becomes a member. |
| A game lasts three hours | Plus an explicit Finish button. Late arrivals and last-minute changes are normal, so a game stays live for the whole of it. One number rather than two: the same three hours decide when the scheduler auto-finishes a game and how much of an evening its calendar event books, so the two can't drift. It was four hours until the calendar feed needed a duration and found none to reuse. |
| Rosters are never frozen for captains | Composition changes on the night; the archive should record what happened. |
| A manual finish or decline can be reopened, until the game is over | Both are one tap on a panel every captain sees, and a wrong tap closes sign-ups for the whole team. Undo is cheap because neither touches the signups — the roster simply comes back, and the participation rows a mistaken finish wrote are removed so the real finish writes them afresh. The cut-off is the same three hours the auto-finish runs on: past them the scheduler would just finish the game again, and there is nothing live to go back to. |
| No undo window on dropping out | Dropping removes you entirely; re-registering puts you at the back. Simple, and it lets an unsure person step aside without holding a seat. |
| A freed seat is promoted automatically and held | The next person is notified and the seat waits. If they go quiet, the captain steps in — no timers. |
| Archive open to everyone, statistics captain-only | Anyone can page back through old games. Aggregate numbers stay private until it's clear which are corrosive. |
| Captains are chat admins, plus grants | Zero setup for a new team, and it matches how the chat is already organised. |
| One chat is one team | A person can be in several teams; calendars stay separate. Other teams can use the same bot. |
| Timezone is set per team by the captain | Not inferred from anyone's device. |
| Localization is first-class from v1 | English, Russian and German from the first release rather than retrofitted. Group messages use the team's language; private messages use each person's own. |
| A franchise is a template, not a live reference | Venue, capacity, price and time are copied onto a game when it's created and stay editable there, so editing a franchise never rewrites past games — and a one-off game, tied to no franchise at all, is simply one where nothing was copied. |
| Reminders are opt-in, per slot, per channel | Three slots, all off by default, each set independently to the group chat or a private message. Only people signed up to a game are reminded. |
| The nudge is mandatory and lives in the group | It can't be opted out of, and it goes to the team chat rather than private messages on purpose: replies like "ten minutes away" then land where the people waiting can see them, with no bot in the middle. |
| The calendar feed shipped in phase 1, not with the app | It needed none of the app — no initData validation, no JSON API, no frontend — only a database the bot already had. What it did cost is the property phase 1 opened with: the bot now has a domain, TLS and one public route. That was weighed rather than discovered. |
| The calendar token lives in the query string, not the path | It is the whole credential, so it must never reach a log. Every log record written during a request carries `RequestPath` in its scope and those scopes are shipped to Seq, so a token in the path leaks the moment anything at all logs — which happened, to an unrelated database warning. The scope does not carry the query string. |
| A game lasts three hours, and that one number does both jobs | It decides when the scheduler auto-finishes a game left alone *and* how much of an evening its calendar event books. It was four hours, and a duration for the feed would have been a second number arrived at separately — which is how two constants drift until they contradict each other somewhere a player can see. |
| A franchise carries a per-weekday schedule | One map from day to start time replaces separate "default time" and "typical days" fields, so the two can't drift apart. Creating a game becomes: pick the franchise, pick a date. |
| A same-day clash warns, never refuses | Two games one evening may be the plan — a 16:00 and a 19:00, or a seat held in a second team as a fallback. The bot knows which seats you hold across teams and the Board doesn't, so it says so privately and leaves the decision where it belongs. Judged on the calendar date each game's own team shows, not on start times overlapping, because "same evening" is what a person asks themselves. |
| The registration reminder is opt-in, captains-only and sent once | A captain who didn't ask for it shouldn't be messaged, and the people who do want it differ on where: it reuses the off / group / DM choice the other reminders have. It is once per game because a game that stays full would otherwise nag every tick, and the once-only claim is spent only when someone can actually be asked — spending it on nobody would mean a captain who opts in tomorrow is never told about a game that has been full since today. Marking the team registered by hand, and undoing it, exist because the bot cannot see the registration happen and a mistaken tap needs a way back. |
| A game moves, it isn't recreated | Declining a game and posting a new one would put everyone back in a fresh queue and show the team two games for one evening. So the date and start time are edited in place, and a start that has already passed is refused. The move notice is mandatory, like the nudge: someone who turns up on the old date has lost an evening, which outweighs having muted reminders. It reaches the reserve too, since a move decides whether they can come at all. It has no setting of its own — a private message for whoever chose one for any reminder and has started the bot, a tag in the group for everyone else, including anyone whose private message was refused. Reminders already sent for the old time are re-armed for the new one wherever the new time is still ahead. |
| A reminder only goes out while it is still true, and only to people who signed up before it | Each slot closes: the evening-before reminder once the morning-of slot opens, the other two at kickoff. Otherwise a game created or moved late got "…is tomorrow" on the day itself. And a reminder brings back something agreed to earlier, so joining after a slot's time skips that reminder: joining an hour before kickoff used to bring two or three reminders straight back. A reserve promoted after the slot signed up before it, and is still reminded. |
| Playing vs reserve is derived, not stored | A signup is who, which game and when; the split falls out of the ordering. Two people tapping for the last seat at the same moment simply get two timestamps. The invariant becomes a property of the data instead of something the code maintains. |

## Questions that were open, and how they were settled

- **When do reminders fire?** Three slots, opt-in, with the times as team settings — see the
  feature list above.
- **Do venue-assigned players count in statistics?** Recorded so the roster is accurate,
  excluded from member statistics. They aren't in the chat and won't recur, so they're stored
  the same way an anonymous guest is: a name with no player attached.
- **Which language do group posts use?** A team setting, defaulting to the language of
  whoever adds the bot and changeable by a captain. Private messages follow each person.
- **What if a game is never declined but wasn't played?** The finished announcement already
  gets rewritten with the final roster, so it carries captain-only buttons — *Mark absent*,
  *Add player*, *Not played*. Correcting it is one tap on a message that already exists, with
  nothing extra posted to the chat.

Remaining parameters — default slot times, the nudge cooldown — are listed in `PLAN.md`.

## Telegram limits worth designing around

- **A bot cannot message anyone who hasn't started it.** The single hardest constraint.
  Quiet, targeted notifications need a one-time push to get people to start the bot; until
  then reminders live in the group and work by tagging.
- **The bot must be a chat admin** to pin, and to see messages that aren't commands.
- **Around twenty messages a minute per group.** Edits get debounced, reminders batched.
- **Mini app buttons don't work inline in groups.** When the app arrives, announcements open
  it through a normal link button carrying the game id.
- **Deep-link payloads are short and untrusted.** They carry an id, never data, and
  permission is always checked server-side.
- **A private in-group (ephemeral) message isn't guaranteed to show.** Telegram Android loses
  one sent while the person is scrolled far up the chat, which is where a tap on a game
  announced days ago comes from. So leaving a game and declining one are confirmed by tapping
  the same button twice, and a private message is never the only way to finish something.
