# Choosing assemblies

An environment carries dozens of plugin assemblies and one or two of yours. **Load
Assemblies** loads all of them and then shows you the short list, because the long one is
not a list anybody can work with.

## What the list shows by default

The **unmanaged** assemblies. That is the state a plugin is in while somebody is writing
it: built, registered straight into a development environment with the Plugin Registration
Tool or a build step, source open in the editor. It is what this tool exists for, so it is
what opens.

Managed means the assembly arrived inside a solution — it was *shipped*, by Microsoft, by
an ISV, or by you in a build that is no longer the one on disk. Its source is not the tree
you are about to write to.

## The two switches

Each carries a count of what it is holding back, so the list is never quietly short:

```
[Load Assemblies]  ☐ Microsoft's (65)  ☐ Managed (3)
```

A [new](#what-is-remembered) row behind a switch is counted on the status line once the
switch is on.

**Microsoft's** — the first party assemblies. They are told apart by their **strong name
signature**, not their name: plugin assemblies must be signed, `31bf3856ad364e35` is a key
nobody outside Microsoft can sign with, and it covers Power Pages, Field Service and the
rest of the optional apps whatever they call themselves and whichever of Microsoft's
several publishers shipped them. Assembly names were tried first and were not good enough:
first party apps ship under their own names, and an assembly of yours called
`Microsoft.Contoso.Crm.Extensions.Plugins` is not Microsoft's.

**Managed** — everything else that came in a solution. An ISV's app, or your own, shipped.

The two govern **separate sets** rather than stacking. Every one of Microsoft's assemblies
is managed too, and if both tests applied to the same row then ticking **Microsoft's**
while **Managed** was off would show nothing at all and the switch would look broken. So a
row that is Microsoft's is counted and shown by the Microsoft switch alone, and the Managed
count is everything managed that is *not* Microsoft's.

Documenting a managed assembly is a real thing to want — the only environment you can reach
is not always the one you develop in — which is why the switch exists rather than the rows
simply being gone. It is the exception, though, so it starts off.

## The filter box

No signature test settles every environment. An ISV's app is neither Microsoft's nor yours,
and nothing on the record says which is which. Typing your own name in the **Filter** box
is the answer that never needs one, and it composes with the switches rather than
overriding them: filter for `Contoso` with **Managed** on and you get the Contoso
assemblies that shipped as well as the ones that did not.

Filtering only hides rows. **It never unticks one**, because a filter is typed a letter at
a time and losing a selection to a keystroke would be unforgivable. So you can narrow the
list, tick **All**, clear the box, narrow it again, and tick more. Anything ticked but out
of sight is counted on the status line:

```
3 assemblies · 12 of 12 classes · 1 out of view
```

The same is true of the switches: turning **Managed** back off hides rows you have ticked
rather than unticking them, and their classes stay in the class list under their own
heading.

The **All** box speaks for the rows on screen, not for the environment, so filtering to
your own name and hitting **All** means all of yours. When some but not all of the visible
rows are ticked it goes indeterminate rather than checked.

## The Source column

The assembly's share of what the source folder scan found, as `matched/total` and the worst
thing among them — `8/8`, `7/8 · 1 not found`, `6/8 · 2 ambiguous`, `8/8 · 1 stale`. Green
means there is nothing to say, amber that something needs a decision, red that a class has
no file at all. Hovering the cell gives the whole breakdown rather than the worst of it.

**Every row on screen gets its numbers, ticked or not.** After **Load Assemblies**, the tool
reads the classes of the rows the switches and the filter show, ten assemblies at a time,
in the background: no panel, no dialog, nothing to wait for. A tick always goes first — one
made while a batch is out waits for that batch only, and **Write** never waits for rows you
did not tick. Turning a switch on or clearing the filter lets the newly shown rows into the
next batch. Rows the switches or the filter hide are never read.

Reading the rows nobody ticked also settles the folder's other question: a class in your
folder registered by an assembly you did not tick is no longer reported as **In folder, not
registered**. That group, and **Registered, no steps**, say *still loading* until the last
batch is in.

Four of its states are not a count, and the cell's tooltip says which:

| Cell | Means |
|---|---|
| *(blank)* | Not read yet, or no source folder chosen |
| `…` | Its classes are being read |
| `—` | Registered, but no step is registered against anything in it |
| `?` | Its classes could not be read; the tooltip says why. Tick it to try again |

A batch that fails shows no dialog, since nobody asked for it; its rows read `?` and the
status line ends in `· 4 not read`. They are not asked for again until ticked — the tick
retries out loud, with a dialog if it fails a second time — or until **Refresh**.

## Isolation

There is no column for it. Dataverse online forces sandbox isolation on everything that is
not Microsoft's, so the column said `Sandbox` down every row you were shown while the
exceptions sat behind the **Microsoft's** switch. An assembly registered in full trust —
which happens on-premises — says so in its tooltip instead.

## What is remembered

The ticks on both lists, the source folder and the output mode, per environment. The folder
and the mode come back as soon as the tool opens on a connection; the folder box is filled
in unless you have already typed one. The ticks wait for the first **Load Assemblies**,
since they need the list: the assemblies you had ticked are ticked again and the classes you
had unticked stay unticked. An assembly that has gone from the environment since is simply
not ticked back.

Only that first load restores ticks. Pressing **Load Assemblies** again in the same session starts
over, as it always has, and **Refresh** keeps whatever you have. The memory is written as
you go rather than when the tab closes, so a crash costs nothing.

Anything on either list that was not there the last time you had the environment open is
**marked with a small green sparkle** after its name, with the reason in the row's tooltip
and a count in the same green at the front of the status line, where cutting the line short
never reaches it:

```
1 new · 3 assemblies · 6 of 6 classes
```

A new row scrolled out of sight gets a green **`↓ 1 new`** tag at the bottom edge of its
list, or **`↑ 1 new`** at the top for one scrolled past. Clicking the tag brings the nearest
one to the middle of the list, along with any other new rows that fit around it, without
selecting or ticking anything; clicking again walks on to whichever are still out of sight.
The class list has the same tag for new classes.

![The new-row tag at the bottom of the assembly list](../assets/changelog-new-tag.png)

For assemblies that means any row the environment lists now and did not list then. For
classes it means one you had not seen, in an assembly whose classes you had looked at
before — or in an assembly that is itself new. Ticking an assembly for the first time does
not mark its whole group; every class in it is unseen, and marking them all would say
nothing.

Since every row on screen is read, a class added to an assembly you never ticked is new
too, from the second time you open the environment. Its row is in no list, so the
assembly's tooltip says it instead: `1 class new since last time`.

The status line counts rows on screen, so it always matches what a scroll would find. A new
assembly behind a switch is counted on the switch while the switch is off.

**A row stays new until you have seen it.** An assembly counts as seen once you tick it,
select it, or hover it long enough for its tooltip; a class once you select it or hover it.
Until then it is marked new again every time you open the environment, so a mark missed in
one session is not lost. Once seen, the mark stays for the rest of the session and is gone
the next time.

One file per environment, beside the tool's other settings in XrmToolBox's settings folder,
named `PluginStepCodegen_memory-<environment>.xml`. Delete it to forget an environment.

## Steps being profiled

**Start Profiling** in the Plugin Registration Tool renames the step `<name> (Profiled)`,
switches it off, and moves its images onto a stand-in step on the profiler's own plugin type.
None of that is your registration, so the tool reads through it: a profiled step is
documented with its own name, its own images and its real on/off state, exactly as if nobody
were profiling it. What gets written does not change when you start or stop profiling.

The window still says so, because a profiling session somebody forgot to stop leaves the real
step switched off. A class with a profiled step wears **a small amber bug** after its name,
and so does its assembly. The row's tooltip names the steps, and the status line counts them:

![An assembly with a step being profiled](../assets/changelog-profiled-mark.png)

```
3 assemblies · 6 of 6 classes · 1 step being profiled
```

The count is of the steps in the listed classes. The bug goes once profiling is stopped and
the list is refreshed.
## What is never listed

Assemblies flagged `ishidden` — internal plumbing the platform registers for itself. Steps
on those are not yours to document and there is no source anywhere to write them into.

The profiler's stand-in steps. They exist only while somebody is profiling, and the step
they stand in for is listed in their place, as above.
