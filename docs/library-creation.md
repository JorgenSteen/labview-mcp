# Creating a library, and listing a VI at target level

Two gaps the IconDemo build of 2026-10-17 had to close by hand: no tool created a `.lvlib` (the
library was written as XML and listed in the `.lvproj` by hand), and `lvai_add_vis_to_project`
could only put a VI into a folder, so a VI meant to sit directly under My Computer was listed by
hand too. Both are tools now. The colleague's fork had neither.

## 1. `lvai_create_library`

NI's route is two VI Server methods, the pair NI's own AddActor provider uses and
`scripts/lvai_create_actor_library.xml` already drove: `{LV.Application}` `Library.Create` in the
ACTIVE project's application instance, then `{LV.Library}` `Save` with the path. The helper is
`scripts/lvai_create_library.xml`; it reads the saved `Path` back and closes the library
reference, because a leaked provider refnum kept a new class in memory past the project close
(`lvclass-creation.md`).

The tool's order follows the open/closed rule in CLAUDE.md - NI's API writes with the project
open, our own file edits need it closed:

1. checks with no LabVIEW: an absolute `.lvlib` path that does NOT exist (an existing one is
   refused, never overwritten), the project file, the description's Windows-1252 text, the
   members' JSON;
2. opens the project and makes it active;
3. `Library.Create` + `Save`;
4. the description through `lvai_set_class_description` (`checkUnsaved=false` - a library made in
   this call has nobody's work in it);
5. closes the project and writes `<Item Type="Library">` at target level, once;
6. the members through `lvai_add_to_library` (NI's `AddItem`, which relinks the callers that are
   LOADED - and the tool loads and saves the others first, §6), then closes again and takes out
   any member entry left loose at target level;
7. verifies from the files: the `.lvlib` is a `<Library>`, its description and members read back,
   the project lists it.

The icon stays a separate call, `lvai_set_owner_icon` with the project closed (`class-icons.md`).

**A typedef `.ctl` is an item of type `VI`**, derived from the extension like `.vi` (since
2026-11-30). Until then `lvai_create_library` with `Mode.ctl` and `Sample.ctl` in `itemsJson`
created the library and answered `ok: false`, `typeNotDerivable`, with no member added; the same
items through `lvai_add_to_library` with `"type":"VI"` were added, the `.lvlib` read
`<Item Name="Mode.ctl" Type="VI" .../>`, and `Sample.ctl`'s nested Mode element relinked to
`Shared.lvlib:Mode.ctl` (the week test, `C:	emp\LVMCP_Wochentest_2026-11-30`).

## 2. `lvai_add_vis_to_project targetLevel=true`

Without it every VI goes into a folder, deliberately: an entry at target level is also what
LabVIEW's own save writes for a VI it adopts, so the tool moves a requested VI OUT of target level
into the folder. `targetLevel: true` is the caller saying target level is meant: the VIs are
inserted before `Dependencies`, nothing is moved, a VI already listed anywhere is not listed again,
and the answer says `targetLevel: true` and `Listed at target level.` An empty `folderName` is
still refused rather than read as target level.

## 3. Measured 2026-10-17, both backends

The same call list on pylabview and grpc, each in a fresh project with two generated VIs
(`Double It.vi`, `Triple It.vi`):

| step | pylabview | grpc |
|---|---|---|
| `lvai_add_vis_to_project targetLevel` | `added: 2`, both directly under My Computer | same |
| the same again | `added: 0`, nothing moved | same |
| `lvai_create_library` with description and both VIs | `ok`, library created over ActiveX, description and 2 members read back, project lists it | `ok`, the same through NI's service |
| the same library again | `libraryExists` | same |
| the members afterwards | `execState 1`, `Double It(21)` = 42, no `VICD` | same |

The loose VI entries were already gone after the members were added: LabVIEW's own save dropped
them once they belonged through the library, so `looseEntriesRemoved` was empty both times.

**A fixture difference found on the way, not a defect of these tools**: a `<FreeLabel _name="c">`
composed without complaint on pylabview and was refused by NI's schema on grpc (`attribute '_name'
is not declared for element 'FreeLabel'`). The composer is more lenient than `ValidateAIXML` about
undeclared attributes; an AIXML document meant for both backends is only proven by grpc.

## 4. `lvai_add_to_library` saves the library FILE first (fixed 2026-11-03)

**The symptom** (session-7 report M3, LabVIEW 2025, seen twice): `errorCode 1` at `Invoke Node in
Edit LVLibs.lvlib:Save All This Library.vi->lvai_add_one_to_library.vi ... Save:Instrument`,
although `AddItem` had happened in memory - the `.lvlib` on disk did not list the item - and the
same call had re-saved 21 unchanged member VIs. Both times the added VI was broken at that moment.

**The cause.** The helper went from `AddItem` straight to `Save All This Library.vi` with `Save
Only Modified VIs and Libraries? (F)` unwired, so it saved EVERY member and stopped at the first
one that could not be saved, before the library file was written.

**The fix, in the helper.** After `AddItem` the library file is saved on its own (`{LV.Library}`
`Save`, the way `lvdqmh_save_library` does it), reported as `library save error`; then `Save All
This Library.vi` runs with only-modified TRUE. The tool counts an item as added once the library
save succeeded; a member that then cannot be saved is reported under `memberSaveErrors`, with
`ok: false`, `membershipSaved` from the re-read `.lvlib`, and a note not to re-run.

**Measured on LabVIEW 2026 over gRPC**, the installed build as the control, each arm with its own
library holding a `caller` that calls a `callee`; a member save failure made deterministic by
adding a READ-ONLY VI (error 8 instead of the report's 1 - the same Save All stop):

| step | installed build (Save All, every member) | fixed build |
|---|---|---|
| add the `callee` (the relink case) | `ok`; caller saved | `ok`; caller saved, same two link records |
| callers loaded from disk afterwards | `execState 1` | `execState 1` |
| add a read-only VI | `ok: false`, error 8 at Save All, **the `.lvlib` does not list it** | `ok: false`, `membershipSaved: true`, error 8 under `memberSaveErrors`, **the `.lvlib` lists it** |
| add one more plain VI | rewrote all five member files, the unchanged caller and callee included | wrote the new VI, the still-pending one and the `.lvlib`; caller and callee untouched |

So the relinking that was the reason for Save All survives only-modified: a caller `AddItem`
relinks is a modified member.

## 5. Access scope and virtual folders (2026-11-11)

The user's rule of 2026-11-11: two or more related NEW VIs go into one new library, its VIs in
virtual folders named for their function, and a subVI that only the library's own VIs call is
PRIVATE. Existing code is not moved into or out of a library unasked.

- **Scope through NI's API, not the file.** `{LV.Library}` `Set Source Scope` takes the item as
  `SourceRef` and NI's `LibraryItemScopeEnum` as `Scope` (1 Public, 2 Private) - the spelling NI's
  own export writes; ValidateAIXML accepted three guessed method names and four guessed parameter
  names alike, by position, so only the export settles it. `lvai_add_to_library` `scope: "private"`
  sets it on each new item and verifies `NI.LibItem.Scope` 2 in the saved `.lvlib`
  (`verify.scopeWrong`). Measured on `experiments\library-2026-11-11`: `Internal Helper.vi` came out
  with the property, `Public Api.vi` (no scope asked) without.
- **Folders** come from `lvai_move_to_folder`, which handles a plain `.lvlib` and creates the folder,
  a nested path `API/Public` level by level - `lvai_add_to_library`'s `folder` refuses one that does
  not exist yet.
- After both, `lvai_exec_state` over the members: membership changes every member's qualified name.

## 6. Regenerating a member keeps its membership (pylabview, 2026-11-14)

A VI regenerated with `lvai_generate_vi` (or converted) over a path a `.lvlib` or `.lvclass` lists
came out LOOSE when its AIXML `_name` was bare: the composer writes the membership (the VI's own
`LIBN`) only for a qualified name, `Lib.lvlib:VI.vi`. The library still listed the file, and a
field project's callers of a private member broke on every regeneration.

Since the upstream merge of 2026-12-02 this is upstream's `LibraryMembership` (#145): before a VI
is composed onto an EXISTING file, the owners that file's own `LIBN` block names qualify a bare
`_name` (in a copy of the document); a name qualified with DIFFERENT owners is refused; a class
member is left to the class tools. The answer says so in `libraryMembership`.

Until that merge the fork did it in the composer (`AixmlComposer.QualifyForOwner`, 2026-11-14):
exactly one `.lvlib`/`.lvclass` in the VI's folder or above that LISTED the target path qualified a
bare name, answered as `libraryMember`. It was dropped for upstream's, which reads the file rather
than the owners' listings. What it covered beyond upstream's: a VI NOT YET ON DISK at a path a
library already lists - that one is now composed loose. In this repository's flow the library is
made after its VIs exist, so the case does not arise there.

NI's gRPC converter is unchanged: it writes no membership for a bare name.

Measured live 2026-11-14 on LabVIEW 2026, pylabview: a VI put into a new `.lvlib` with
`lvai_create_library`, then regenerated with `lvai_generate_vi` from the same bare-named AIXML. The
branch build answered `libraryMember`, the file's `LIBN` named the library and `lvai_exec_state` read
it executable inside the project. The previous build (a75c108), same call, answered `ok: true` and
wrote the VI with no `LIBN` - loose, while the `.lvlib` still listed it.

## 7. Taking a VI out of a library: `lvai_remove_from_library` (2026-11-14)

A field project found no tool for it, and removing the `<Item>` from the `.lvlib` and saving left the
VI claiming the library. Measured on LabVIEW 2026 with a one-VI library: NI's `{LV.VI}`
`DisconnectFromLibrary` (no arguments; LMock uses it) plus the VI's `Save.Instrument` in the active
project's instance took the library out of the VI's own `LIBN` - every stage error 0 - but the
`.lvlib` still listed the VI, even after `{LV.Library}` `Save` in the same run. With the `<Item>` then
removed from the file (project closed), the project opened clean: the VI loaded loose, `execState`
1, and the project's close left the `.lvproj` byte for byte as it was.

So the tool does both halves: the helper (`scripts/lvai_remove_one_from_library.xml`) disconnects and
saves each VI with the project active, the project is closed, each VI's `<Item>` is removed from the
`.lvlib` (any folder depth, self-closing or carrying a private item's `NI.LibItem.Scope`, LabVIEW's
formatting and BOM kept), and with `keepInProject` (default) the VIs are listed at the project's
target level. `verify.stillClaimsLibrary` (the VIs' `LIBN`) and `verify.stillListed` (the saved
`.lvlib`) must be empty for `ok`. A caller that named the VI by its qualified name relinks to the
loose VI on load - check the callers with `lvai_exec_state`. Classes and class members are refused:
not measured.

## A project listing does not put a library's members back (2026-11-19)

Symptom, a timed build of 2026-11-18: right after `lvai_add_to_library scope=private`, an
unrelated `lvai_add_vis_to_project` (three VIs into `Controls`) answered `restored: 4` and the
four new private members were loose project entries again, under `Controls`. LabVIEW's close had
dropped their loose entries - correctly, a project lists the library and not its members - and the
listing step took every VI "listed before, gone after" for a victim of the close and re-added it
into the folder of the CURRENT call. The next save removed them once more, so the final project
was clean, but only by luck of the order.

Since 2026-11-19 (`TestTools.RestorePlan`, `LvClass.OwnedMemberPaths`): a VI that a library or
class listed in the project owns is not restored (`notRestoredOwnedByLibrary` names it), and any
other VI goes back into the folder it was in (the innermost one; target level for none), not into
the call's folder. What this gives up: a VI that was in a NESTED folder whose folder LabVIEW's save
also dropped comes back in a top-level folder of that name; and the old behaviour of gathering
restored VIs in the requested folder is gone - a caller that relied on a restore to move a VI must
name it in the call.

## 8. Regenerating a library member keeps it a member, by the file's own owners (2026-11-21)

Section 6 is the same rule from the LIBRARY's side (the `.lvlib` or `.lvclass` that lists the
path); this one reads the owners out of the file being replaced. Both run: this one first, and
section 6's leaves a name that is already qualified alone.

**The symptom.** An agent regenerated `Sample Logger.vi`, the public member of
`Sample Logger.lvlib` that calls the library-private `Process Command.vi`, from AIXML whose
`<VI _name>` was the bare `Sample Logger.vi`. The composer wrote the file with NO `LIBN` block: it
was no longer a member, LabVIEW refused its call ("This VI cannot access the referenced item in
private scope") and it read execState 0. The agent put `Sample Logger.lvlib\3ASample Logger.vi` in
`_name` by hand. Reproduced on copies of the application folder with the composer alone: bare name,
no `LIBN`, execState 0; qualified name, `LIBN` written, execState 1.

**The rule, on the pylabview backend** (`LibraryMembership`, in the convert step every
`lvai_generate_vi` goes through): before composing onto an EXISTING file, the owners that file names
for itself (its `LIBN` block) decide the name -

- a bare `_name` is qualified with them, in a copy of the document - the caller's AIXML is not
  edited - and the answer says so under `libraryMembership` (`nameRewritten`, `composedAs`);
- a `_name` already qualified with the same owners is left alone;
- a `_name` qualified with OTHER owners is refused as `libraryOwnerMismatch`: moving a VI between
  libraries is `lvai_add_to_library`'s job;
- a loose file, a new path and a CLASS member (an owner chain with a `.lvclass` in it) change
  nothing - the class tools give their members their class themselves.

`LibraryMembershipTests`. The grpc route is unchanged and was not measured for this.

## 9. Callers outside the items relink only while loaded (2026-11-23)

**Symptom.** A cold build put `Sensor.lvclass` into `ChangeTests.lvlib` after its Caraya tests were
written. `lvai_create_library` answered `ok`, `Main.vi` (an item too) and every class member read
`execState 1` - and all four test VIs were eBad: `Missing subVI Sensor.lvclass:Add Reading.vi`, and
each class constant `Refers to a missing LabVIEW class`. The test VIs sat in the project's `Tests`
folder, not in the library, and were not loaded when the class was added.

**Measured on a two-file reproduction** (now the fixture `Fixtures/library-relink`):

| item added | caller outside it | caller loaded during the add | caller afterwards, read cold |
|---|---|---|---|
| `Cls.lvclass` (static member `Touch.vi`) | `C.vi`: class constant into `Cls.lvclass:Touch.vi` | no | eBad, the two errors above |
| `Cls.lvclass` | `C.vi` | yes, then saved | execState 1 |
| `A.vi` (plain VI) | `B.vi` calls `A.vi` | no | execState 1 |

So `Save All This Library.vi` relinks what LabVIEW holds in memory. A plain VI's caller found the
renamed `Lib.lvlib:A.vi` at its path anyway; a class's qualified name did not resolve. A relink
also sets no Mods bit, so the caller is saved because it is LISTED, not because it looks modified
(`lvai_save_modified_vis` saves every listed path).

**What the tool does now** (`relinkCallers`, default true): before the first `AddItem` it scans
every `.vi`/`.vim` under the project folder, and every one the project lists elsewhere, for link
records that POINT AT an item's path - for a class item also at each member VI's - leaving out the
items and the class's own members (`LibraryTools.OutsideCallers` over `CallerScan`). The path is
read from each link's `PTH0` record (`ViFile.LinkedPaths`): a relative path against the caller FILE
treated as a directory, so the fixture's `B.vi` links `['', 'A.vi']` and `C.vi`
`['', 'Cls', 'Touch.vi']`. A caller is then sorted three ways, and only the first is ever touched:

| `callers.` | what it is | what happens |
|---|---|---|
| `found` | listed by the project (outside Dependencies and Build Specifications; members of its own libraries and classes count) | opened through the active project, relinked by the add, saved: `saved` / `notSaved` |
| `notInProject` | calls an item, the project does not list it | reported, never opened or saved - it keeps the old link |
| `protected` | calls an item and lies in `vi.lib`, `instr.lib`, `user.lib` or `LVAddons` | reported, never opened or saved |

A caller that does not open stops the call before anything is added (`callerOpenFailed`); one that
is not saved makes `ok` false. `listCallersOnly: true` (with `projectPath`) answers the three lists
from the files and stops: nothing added, LabVIEW not touched.

**Until 2026-11-28 the scan matched FILE NAMES** (`ViFile.Links`) over the whole folder tree, and
this section said "a same-named file elsewhere costs one load and one save, never a missed caller".
Issue #163 measured what that save is: a 51-VI driver whose API VIs carry the vendor driver's names
(`Initialize.vi`), with the vendor's copy under the project folder. Adding 41 VIs ran 6 minutes,
opening the vendor's VIs (and, through their links, the vendor's LVAddon) to SAVE them at the end -
about 2 000 vendor VIs rewritten in LabVIEW 2026; LabVIEW was killed first. Reproduced from the
fixture files as `ASameNamedVendorCopyIsNoCaller`: `A.vi` and `B.vi` copied into `Vendor\`, where
`Vendor\B.vi` links its OWN `A.vi` - the name scan returned both `B.vi`s, the path scan only the
project's.

## 7. `lvai_remove_from_library` (taken from the JorgenSteen fork, measured here 2026-11-27)

The opposite of `lvai_add_to_library`: each VI is disconnected through NI's `{LV.VI}`
`DisconnectFromLibrary` and saved with the project open and active, then the project is closed and
the VI's `<Item>` is taken out of the `.lvlib` file, because LabVIEW's own library save keeps
listing a disconnected VI. The verdict comes from the files: `verify.stillClaimsLibrary` (the VI's
own LIBN) and `verify.stillListed` (the `.lvlib`) must both be empty.

Measured on LabVIEW 2026 (26.3.1, 32-bit), pylabview backend, on a copy of a three-member library
(`Tank Main.vi` calling the private members `Scale Level.vi` and `Level Alarm.vi`):

| removed | result |
|---|---|
| `Tank Main.vi`, which nothing calls | `ok` true in 3.6 s; both verify lists empty; the project closed with `projectRewrite.changed` false; no dialog |
| `Level Alarm.vi`, which `Tank Main.vi` calls | the caller was left modified in memory and the helper's close raised the modal "Save changes before closing?" (`Tank Fill.lvlib:Tank Main.vi has unsaved changes`). The call waited 601 s behind it, `removed` was empty and the `.lvlib` unchanged. The dialog was answered by hand with Don't Save |

So a VI that another file under the project's folder calls is refused from the files, before
LabVIEW (`hasCallers`, each caller named, 0.1 s on the second case, nothing changed), unless the
caller leaves in the same call. The fork's description said such a caller "relinks to it as a
loose VI"; that was not what the second row showed. What it gives up: a called VI cannot be taken
out alone, and the caller search is by file name (`InPlaceEditTools.Callers`), so a same-named VI
elsewhere under the folder blocks too. Not measured: removing a caller and its callee in one call.

**Added 2026-11-27 after the DosingLine run**, where the class agent took `Litres To Gallons.vi` out
of `Dosing Line.lvlib` and was refused for `Format Flow.vi` (called by `Dosing Main.vi`):

- `hasCallers` names each caller's library or class (`callerOwners`, from its LIBN) and lists the
  callers in the SAME library (`callersInThisLibrary`): taking those out too changes the library's
  own API, which is the user's decision. The agent had read the membership from the `.lvlib` itself.
- `projectFolder` lists the removed VI in a project folder in the same call; it was listed at target
  level and moved with a second `lvai_add_vis_to_project`.
- A library FOLDER the removal leaves empty is removed with it (`emptyFoldersRemoved`, default on;
  a folder empty before is kept). The library kept an empty `API` folder, and no tool could remove
  one. The removal is a text edit of the `.lvlib` with the project closed, like the item's.
- **A VI that calls PRIVATE members is refused** (`callsPrivateMembers`, the private callees named per
  VI). Measured the same day on a copy of the project: `Dosing Main.vi`, which calls the three
  private helpers, left the library with `ok` true and then read eBad - "This VI cannot access the
  referenced item in private scope" for each helper. `hasCallers` looks at who calls the leaving VI;
  this looks at what the leaving VI calls.
- **A caller leaving WITH its callees is refused too** (`hasCallers` counts it since this day; the
  text above said "unless the caller leaves in the same call" and "Not measured: removing a caller
  and its callee in one call"). Measured on the copy, `Dosing Main.vi` with its three helpers:
  caller first, every step answered ok and the caller read eBad - "Missing subVI
  Dosing Line.lvlib:Scale Flow.vi", it kept the qualified names; callees first, the caller was
  modified in memory and LabVIEW raised the modal "Save changes before closing?" (answered by
  hand with Don't Save). No order is safe, so such a group stays in the library until a route
  that relinks the caller is measured.
