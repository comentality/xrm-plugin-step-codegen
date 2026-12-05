# Design

## New-assembly cue and background source stats (designed and built 2026-12-05)

Two complaints from using the tool:

1. When Load puts the ticks back from memory, nothing on screen says that a new assembly is
   waiting further down the list, out of view.
2. Only the ticked assemblies get Source numbers (`8/8`, `7/8 · 1 not found`). The rest of
   the list says nothing about the folder.

Settled with the user: the edge tag plus the status-line fixes for (1); for (2), fetch the
rows on screen, starting on its own after Load.

### Why the existing cue fails

The row already gets the green new mark, and the status line already ends in `· 1 new`. The
cue fails for three reasons:

- The count is the **last** part of a grey `AutoEllipsis` label in the narrowest pane. Once
  the remembered ticks come back, the line is `3 assemblies · 12 of 12 classes · 1 new` and
  the end is what gets cut.
- The mark is on the row, so a row out of view shows nothing.
- `RestoreMemory` writes the list down as seen straight after marking it. A new row you miss
  in one session is no longer new in the next.

A new row hidden by the Managed or Microsoft switch is counted nowhere.

### 1. The cue

**Edge tag.** `MarkedListView` gets an optional edge tag that one of its `RowMark`s drives.
While a row wearing that mark lies wholly below the visible rows, it paints a small pill at
the bottom edge, e.g. `↓ 1 new`. A row wholly above gets `↑ 1 new` at the top edge. The pill
is green like the mark, uses the list's font, and sits inside the client area clear of the
scrollbar.

- Clicking it calls `EnsureVisible` on the nearest such row in that direction. It does not
  select, tick or take focus. Further clicks walk on to the next one.
- The cursor turns to a hand over it, and a click there is swallowed rather than reaching the
  row underneath.
- It is generic, so the class list gets the same tag for new classes at no extra cost.
- **Trap:** a ListView scrolls by moving pixels and repaints only the strip that comes into
  view, so a pill fixed to the client area would be dragged along and smear. On `WM_VSCROLL`,
  `WM_MOUSEWHEEL` and the end-of-scroll notification, invalidate the pill's old and new
  rectangles. Turn on the double buffer (`LVS_EX_DOUBLEBUFFER` through `DoubleBuffered`) so
  that doesn't flicker.

**Status line.** The count goes first: `1 new · 3 assemblies · 12 of 12 classes`. That is the
part an ellipsis never reaches.

**Switches.** A switch whose hidden rows include new ones says so: `Managed (3 · 1 new)`.
That is the only place a new row behind a switch can be counted.

**New until acknowledged.** `SessionMemory` gains `UnreadAssemblies` and `UnreadTypes`: the
rows marked new that were not acknowledged.

- An assembly is acknowledged by ticking it, selecting it, or hovering it long enough for its
  tooltip (the tooltip is what says "New since you last had this environment open").
- A class is acknowledged by being selected or hovered. Its tick says nothing, because
  classes arrive ticked.
- The mark stays for the rest of the session either way, as the current comment on
  `_newAssemblies` argues. Acknowledgement only decides whether the row is new again next
  session.
- An unread id is dropped once the environment no longer lists it.
- Both lists' tooltips now go through `CellTips`, which landed on main on 2026-12-05 from
  another session. "Hovered" means `CellTips` showed that row's first-cell tip, so it needs a
  small event for that.

### 2. Source stats for every row on screen

**What gets fetched.** These are called "surveyed" assemblies below. They are the rows shown
by the switches and the filter at the moment the fetch lane is free, minus what is fetched,
in flight, or already failed this generation. On Load that is normally every row the
switches show, because the filter starts empty. Turning a switch on or clearing the filter
lets the newly shown rows into the next pass. Hidden rows are never surveyed.

**One lane, two speeds.** `LoadCheckedTypes` becomes `FetchNext`, still one question at a
time:

1. **Ticked assemblies first, as now:** `WorkAsync`, the panel, Cancel, and an error dialog.
2. **Survey second, otherwise:** a silent `Task.Run` over a chunk of up to 10 assemblies. It
   shows no panel and no dialog, and is cancelled by a `CancellationTokenSource` handed to
   `GetPluginTypes` as its `cancelled`. Load, Refresh and `Dispose` cancel it.
3. When either lands, it calls `FetchNext` again.

A tick made while a survey chunk is out waits for that chunk, which is at most its four round
trips. If the ticked assembly is in that chunk, its classes arrive with it.

**State.**

- `_typesInFlight` keeps its meaning: what the ticks asked for.
- A new `_surveyInFlight` and `_surveyFailed` sit beside it.
- `Outstanding`, which holds back Write and the ledger's counts, becomes "loading, or a
  ticked assembly is in either set". A survey of rows you didn't tick never holds back Write.
- A new `SurveyPending` holds back the two findings that are claims about every registration
  there is: "In folder, not registered" and "Registered, no steps". Their headings say
  "(still loading)" as they do now.
- The survey takes part in the stale-result guard: it carries the generation and is dropped
  when the generation has moved on. `PostWork` checks `IsDisposed`/`IsHandleCreated` first,
  then the generation, and only then touches any in-flight set.

**When a survey chunk fails.** There is no dialog, because nobody asked for it. Its
assemblies go into `_surveyFailed`, which stops the lane retrying them in a loop. The Source
cell reads `?` in grey, with the tooltip "Could not read its classes: <message>. Tick it to
try again." The status line gains `· 4 not read`. Ticking one sends it down the ticked lane,
which retries and shows the dialog if it fails again. Refresh clears `_surveyFailed`.

**The scan matches everything fetched, not just what is listed.**
`SourceScanner.Scan(folder, registered, ...)` is handed every fetched type. A class's verdict
depends only on its own name and namespace (`SourceIndex.Find`), so this cannot change a
ticked class's verdict. `_staleTypes` is computed for every match, not only for rows in the
class list. The class list, the middle ledger and `ScanSummary` keep filtering to what is
listed, so they look exactly as they do now.

**What the change fixes along the way.**

- An assembly that has been fetched and then unticked would show a green `0/N` today,
  because its classes are not in `scan.Matches`. This is read from the code and has not been
  reproduced. After the change its numbers are real.
- The folder's classes from assemblies you haven't ticked stop being reported as "In folder,
  not registered", once their assembly has been surveyed.

**Memory.** Surveyed assemblies count as fetched, so `FetchedAssemblies` and `SeenTypes`
cover every row on screen. From the second session on, a class added to any shown assembly
is new. The assembly's tooltip says `2 classes new since last time`, ticked or not.

**Cost.**

- Each chunk is the same four round trips a tick costs. The entity-columns request rides
  along, as it does now.
- Each chunk that lands sets off a rescan, and that reads the folder again. The debounce
  should merge back-to-back chunks. If `perf.ps1` shows otherwise, reuse the last
  `SourceIndex` until the folder changes or a Write happens.
- `StateOf` now runs for every matched type rather than every listed one. Time it with
  `perf.ps1` on the fixture.
- Refresh throws away everything fetched, so the survey runs again. That is the point of
  Refresh.

### Tests

**Slow bench (`slow.ps1`).** Each new scenario has to fail against the current code, or, for
one written after the fix, against a deliberate break of it:

| Scenario | Pins |
|---|---|
| `survey-yields-to-tick` | A tick made during a slow survey chunk gets its classes, and Write is enabled by the time they land, not when the survey ends |
| `survey-fails-quietly` | A failed chunk raises no dialog and its cells read `?`. Ticking one retries it, and a second failure shows the dialog |
| `survey-close` | Closing the tab mid-chunk throws nothing |
| `survey-refresh` | A chunk overtaken by Refresh is dropped, and the answer kept is the newer one |
| `survey-findings-wait` | "In folder, not registered" says "still loading" until the last chunk lands |

**UI harness.**

- With a new assembly below the fold, the tag shows and a click brings the row into view.
- The tag is gone once the row is visible.
- No smear after a wheel scroll.
- The status line starts with `1 new`.

The tag gets a cropped shot for the changelog.

**Memory.**

- A new row you don't hover is new again next session.
- A row you hover or tick is not.

### Docs to touch

- `docs/choosing-assemblies.md`: the Source column section (it now covers every row on
  screen) and the new mark.
- `tests/README.md`: the scenario table.
- `CHANGELOG.md` under Unreleased, with a bolded lead and a shot for each visible change.

### As built

Built as designed, except where this list says otherwise.

- **Cancel and a failed tick.** A ticked assembly whose fetch was cancelled or failed goes into
  `_calledOff`. Neither lane asks for it again until it is ticked again, so the survey does not
  quietly re-ask what somebody called off. The lane then carries on with the survey: only Load,
  Refresh and `Dispose` cancel a survey chunk, as designed. A failed tick also puts `?` in its
  cell, whose tip then says to untick and tick it again.
- **Kicking the survey.** A switch or a filter change restarts the same 120 ms wait a tick does,
  `_checkSettled`. A tick in the same moment therefore still goes first. Only a tick rebuilds the
  class list (`_settleRenders`). A landing survey chunk rebuilds it only if a ticked row rode
  along; otherwise it rescans and redraws the numbers, so scroll and selection survive.
- **No survey without a connection or a list.** `SurveyTargets` is empty while `Service` is null
  or nothing has loaded, which keeps the UI harness shots free of `?`.
- **The smear.** Rather than invalidating the tag's old and new rectangles, any message that moves
  the rows (`WM_VSCROLL`, `WM_MOUSEWHEEL`, `WM_KEYDOWN`, `WM_SIZE`, `LVN_ENDSCROLL`) invalidates the
  whole list. The double buffer was already on for all three lists. Without this, a wheel notch
  leaves nothing pending: the rows and the tag move as pixels and nothing repaints them.
- **The scan** runs as soon as anything has been fetched, an empty assembly included, so the
  findings can say "still loading" from the first chunk on. `StateOf` now runs once per matched
  class per render into `_writeStates`, and the panes read it. Before, every listed class was
  computed twice, so for a list of ticked classes the cost is about what it was. It now also
  covers surveyed classes. `perf.ps1` passes every budget at the three sizes and at 4000 files
  with 300 classes (scan 0.70 s in the background, render 37 ms). Rescans are not debounced
  across chunks, since chunks land seconds apart, so a list read in ten chunks scans ten times
  in the background.
- **Unread classes** from an assembly not fetched this session are carried forward as they are.
  One whose assembly was fetched and no longer lists it lingers as a dead id, which is harmless.
- **The assembly tip** names new classes ("1 class new since last time") only for an assembly
  that is not new itself.
- **Hover acknowledgement** is wired through `CellTips.Shown` but not yet exercised: the bench
  windows are off screen and `CellTips` reads the real pointer, so it waits for a manual check
  (tests/README.md, "The assembly list"). Ticking and selecting are covered by the memory
  scenario.
- **Upgrading** from v1.4.1 memory needs nothing: it already saved `FetchedAssemblies`, and a
  class is only new against an assembly in that list, so the survey's first read of a row
  nobody ticked marks none of its classes. The missing `Unread*` lists read as empty.
- **The tag** is centred on the edge. `MarkedListView.TagCount`, `TagBounds` and `ShowNextTagged`
  are public for the UI harness.
- **A click on the tag** does not use `EnsureVisible`, which left the row on the edge the eye had
  just left. It scrolls with `LVM_SCROLL` so the nearest row lands mid-list, together with the
  run of other tagged rows that fits in the view with it, choosing the run that holds the most.
  The list clamps at its ends. The user asked for this on 2026-12-05 after a first look.
- **The switches carry no new count.** `Managed (3 · 1 new)` was dropped on the user's word
  after a first look: a switch reads `Managed (3)` whatever is behind it, and a new row there is
  counted on the status line once the switch is on.
- **The count is green**, the new mark's colour, on the user's word the same evening.
  `StatusLabel.Lead` draws the whole line twice, through a clip either side of the count, so the
  glyphs and the ellipsis fall where one plain draw puts them. `TextRenderer` ignores a
  `Graphics` clip unless it is passed `PreserveGraphicsClipping`.

### Parked

- One light query of every `plugintype` name on Load would make "In folder, not registered"
  true even for a class registered in an assembly the switches hide. Today, and after this
  change, such a class is wrongly reported.
- A cue on the assembly row for "has new classes inside", beyond the tooltip line.
