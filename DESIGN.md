# Lightless Client Design

Buckle in: there's a lot going on under the hood. This doc explains the core
of the syncing system in the client, from outbound to inbound to realization.

The client is a set of cooperative subsystems. Major areas of concern are the
sync plugin IPC integrations, local capture (building character data), outbound
data distribution, inbound data handling, and sync data realization (turning the
inbound data into real plugin IPCs).

Things are complex because the plugin needs to be able to handle:

* Integrated plugins being enabled or disabled at any time
* Network connections dropping and reconnecting at any time
* Pair membership or permissions (pausing) changing at any time
* Inbound pair data arriving at any time
* Local character data changing at any time
* In-game characters arriving and disappearing at any time
* Things like minions being summoned at any time, including during realization

This is in addition to features like automatic texture compression, model
decimation, height calculation, animation validation and repair. Overall,
syncing character data like this is just a Difficult Problem. It's possible to
hack together something that "works okay most of the time", but handling all the
various race conditions and edge cases, without going crazy, and without
murdering performance, demands a pretty robust architecture.

## Core Vocabulary

A couple core types to keep in mind:

* `PairChangeType` - a flags enum in the API identifying kinds of synced
  character data. Most values map to one plugin; Penumbra gets both
  `Manipulation` and `ModdedPaths`.
* `ObjectKind` - another API enum, discriminating `Player` vs `Pet` etc.

The `CharacterSync*` and `CharacterField*` families of classes represent the
core vocabulary of the system. A `CharacterFieldKey` is a `(PairChangeType,
ObjectKind)` value, such as `(Glamourer, Player)` or `(Glamourer, Pet)`.
`CharacterFieldValue` is either a string or a list of files.

`CharacterSyncSnapshot` is effectively an immutable dictionary of
`CharacterFieldKey` to `CharacterFieldValue`. Semantically, it is "total": a
snapshot means every field has a value, and a missing value really means that
value is empty (such as not having Honorific enabled). `CharacterSyncPatch` is
the partial version of a snapshot, where a missing field means merely "this
patch doesn't touch that field".

Snapshots and patches are used all over the place:

* An integration capture returns a patch containing that integration's fields.
* Local capture folds those patches into the previous snapshot to produce a new
  total snapshot.
* Inbound updates are reduced into patch-valued raw desired state, because some
  fields may still be unknown before the first full baseline.
* Outbound distribution uses a total desired snapshot, patches to record
  preparation progress, and a total snapshot for each recipient's last
  successful assertion.
* Player realization records successfully applied fields in an acknowledged
  patch. It materializes a snapshot from that patch when comparison or redraw
  planning needs one.

In essence, pair data flows through the system in terms of patches and
snapshots. Each subsystem uses these to track what the desired state is and what
it's done so far. This 'reconciliation' pattern mostly eliminates the need to
carefully ensure every sequence of events is handled correctly, imperatively.
This system is more 'declarative'. Of course, connection, plugin, and target
lifetimes still require careful consideration at the "boundary" where we
actually perform mutations.

`CharacterSyncAlgebra` implements operations to handle snapshots and patches. It
knows how to convert between a snapshot and the full `CharacterData` wire DTO,
how to convert between a patch and a visual or mod delta, how to diff two
snapshots, and the like.

## Plugin Registry

Most of the core pair handling code is totally unaware of the different sync
plugins and their integrations, by design. Otherwise, adding or adjusting plugin
behavior would span dozens of files and hundreds of call-sites. (That's how it
used to work.)

The `IntegrationRegistry` maintains a central set of
`CharacterFieldIntegration`s. Each integration has its own `LocalCaptureSlot`,
which defines how its local data is captured. `LocalCaptureResult` is,
naturally, the result of a single integration's local capture; it has a
`CharacterSyncPatch` with the field(s) maintained by that integration, as well
as potentially a mod capture "sidecar" for Penumbra.

The registry also defines "topology" for the character integrations: capture
membership, which apply steps run before and after Penumbra manipulation,
cleanup membership, optional plugin warnings, and so on.

(Aside: Penumbra only loosely uses the integration framework skeleton, since
it's so key to Lightless and has very particular semantics.)

Each integration also defines one or more `CharacterFieldDefinition`. Every
concrete `PairChangeType` value has one definition, so every character
integration has one, except Penumbra which gets two. The field definition
encapsulates which object kind(s) the field applies to, whether it contains text
or files, how it is encoded in the `CharacterData` wire DTO, whether it may be
applied before an inbound baseline, and its local capture debounce.

## Local Capture

Capture refers to "capturing" local data from all character-field integrations
and bundling it up into one coherent snapshot.

`CacheCreationService` is where it all begins. It subscribes to a variety of
events, and coordinates:

* `LocalCaptureActorState`, which owns pending full and incremental work,
  debounce deadlines, and retries
* `LocalCaptureActorWorker`, a simple worker loop which sleeps until signalled
  or until the next deadline
* `PlayerDataFactory`, which is responsible for actually executing full and
  incremental capture, once it's appropriate to do so
* `LocalCharacterDataSnapshotStore`, which holds the snapshots built by
  PlayerDataFactory

Capture can be "full" or "incremental". A full capture attempts to
authoritatively recapture every field belonging to the requested object kinds.
The initial all-object capture establishes the first baseline, but later full
captures may target only the object kinds which need refreshing. This is also
where expensive work like animation validation happens. Incremental capture is
triggered by specific integration events: changing an Honorific title, for
example, reads only Honorific data.

`PlayerDataFactory` is where the real work happens. Its capture methods walk the
`IntegrationRegistry`'s capture integrations and fetch data from their capture
slots. Each integration returns a patch. Both full and incremental capture
overlay those patches onto the previous `CharacterSyncSnapshot` and return a
new candidate snapshot, along with Penumbra sidecars and the scheduling facts
`CacheCreationService` needs.

That candidate is committed only after the capture attempt completes. If an
optional integration is temporarily unavailable or fails during a full
capture, its last value is preserved; confirmed plugin disablement instead
captures an empty value, which clears the field. Penumbra and Glamourer remain
required for full capture.

CacheCreationService then commits those capture results to the
`LocalCharacterDataSnapshotStore`. As a reminder, those snapshots can be turned
into API DTOs via `CharacterSyncAlgebra`.

LocalCharacterDataSnapshotStore forwards them to the
`PairOutboundDistributionCoordinator`, which brings us to... Outbound.

## Outbound

`PairOutboundDistributionCoordinator` handles most outbound concerns. It tracks
a few different things:

* Pairs eligible to receive outbound data, from the `PairManager` - these are
  paired, online, unpaused players who are visible nearby
* The desired `CharacterSyncSnapshot` from local capture
* Patches recording which desired fields have been prepared and what values are
  actually sendable
* A dict mapping recipients to the last snapshot successfully asserted to each
  one

The coordinator's work loop is continuously driving convergence. Once a new
desired snapshot arrives, it prepares the snapshot for distribution step by
step, starting with Pulsar files, Penumbra files, and the rest.

Once the prepared projection has settled - which may include removing ineligible
files, such as those that exceed upload limits - the work loop advances to
constructing a plan to send the snapshot to eligible pairs. It does so by
diffing the previously asserted snapshot for each pair against the prepared
projection, as well as considering the pair's capabilities (does it support
delta updates) for route selection.

Ultimately, it uses `CharacterSyncAlgebra` to translate the snapshot into the
appropriate API wire DTO, and invokes SendFullAsync, SendVisualBatchAsync, or
SendModsAsync. If that SignalR call succeeds, the snapshot is tucked away in
the asserted dict for later reference.

Caveat: Asserted means the send API call was accepted, not that the recipient
definitely received and applied it. Introducing a client-to-client ACK system
would probably make things more reliable, in the future.

## Inbound

Inbound is significantly trickier. The active
`ConnectionInboundCallbackScope` first admits and orders SignalR callbacks, so
callbacks from a retired connection cannot act on its replacement. `PairManager`
is where full character data and deltas then enter the pair-data system. It
immediately translates the wire DTO into a `CharacterSyncSnapshot` or
`CharacterSyncPatch`, then hands it to the appropriate `Pair`.

A `Pair` represents the remote user, regardless of whether their character
currently exists in the game world. It owns that user's `InboundDesiredState`:
the latest pair data we have received, the **raw desired state**. Receiving data
updates this state even when the pair is invisible, incompatible, or otherwise
unable to be applied right now.

Two problems:

* A delta can arrive before the first full update. These are retained in
  `PendingBeforeBaseline` and folded into the full baseline when it arrives.
  A delta made entirely of fields that are safe without a baseline may be
  applied early.
* Data can arrive before `PairManager` has created the `Pair`.
  `PendingInboundUpdateBuffer` performs the same reduction temporarily and
  drains the result into the pair once it exists.

`InboundDesiredState.Authority` is a patch, not a snapshot, because it also
answers "which fields do we actually know?" Before the first full baseline, a
missing field is unknown and must not accidentally become an instruction to
clear it. Once a full update arrives, every schema field becomes authoritative,
including fields whose desired value is empty.

When a pair has a usable in-game runtime, `PairRuntimeController` owns its
current `PairHandler`. The controller creates, lends out, and retires handlers.
A handler belongs to one runtime lifetime. If that runtime must be replaced -
for example, because its online identity changed - the old handler is required
to finish retiring before its replacement is published. A character appearing,
disappearing, or being replaced within that handler is tracked separately as a
target incarnation. Together, those boundaries keep old work from leaking onto
a new game object.

Before publishing desired state to a handler, `PairInboundFilterPolicy` applies
pair permissions and local filters. This produces `PairEffectiveDesiredState`,
or the **effective desired state**: the version of the remote data this client
should actually realize. It carries both the projected values and the patch of
fields which are authoritative. The raw state remains on the `Pair`, so changing
a filter or permission can recompute the effective state without waiting for
the sender to transmit everything again.

So these are the three core states:

* **Raw desired** is what the other client most recently sent.
* **Effective desired** is raw desired after permissions and filters.
* **Acknowledged** records what has been successfully applied.

`PairHandler.ApplyLastReceivedData` publishes one effective desired state to
both the player reconciler and the owned-object coordinator. From that point,
both continuously work towards it.

## Realization

Realization is the process of taking the effective desired state, doing
preparation (downloading files and such) - which produces another snapshot -
and then using the integration system to actually issue IPCs.

Ordinary plugin integrations implement `IFrameworkCharacterApplyStep`. This
interface connects a `CharacterFieldDefinition` to the IPC operation which
applies that field. It provides the field definition, plugin name, current IPC
state, whether the plugin is required, and an `ApplyOnFrameworkThread` method.

`PairIntegrationApplyRunner` is the other half. Given a prepared snapshot and
the `PairChangeType`s selected by the realization plan, it selects the
corresponding apply steps. For each one, it uses the field definition to read
the desired value for the target's `ObjectKind`, checks plugin availability and
target admission, and calls the integration. The result says whether the field
was applied, deferred until an optional plugin becomes available, or must be
retried.

The `IntegrationRegistry` provides the ordering for these steps. Glamourer can
run before Penumbra manipulation, while everything else runs afterwards.
Penumbra's mod collection and manipulation work use separate structural stages.
Pulsar also has a specialized path because its files must be prepared before its
final framework-thread apply.

The player's work is owned by `PairHandler.PairPlayerReconciler`. It compares
effective desired state with `PairPlayerApplyState`, which records the fields
successfully applied so far. That difference becomes a realization plan. The
plan is handed to `PairHandler.PairPlayerRealizationRunner`, where files are
downloaded and prepared, plugin-specific data is prepared, and finally the
integration IPCs are invoked on the framework thread.

Realization is allowed to settle one field at a time. If Honorific succeeds but
Moodles needs to retry, Honorific can be acknowledged without pretending the
Moodles field also worked. A missing optional plugin can wait for a plugin-ready
event, while a transient failure can use a timed retry. Runtime policy can also
defer live application during combat, cutscenes, GPose, zoning, or other unsafe
moments without losing the desired state.

Preparation and application have deliberately different lifetimes. A simple
Honorific title change shouldn't cancel a large download that was nearly
finished. Two concepts enable this: a realization attempt has two phases,
preparation and application, with separate cancellation controls. An attempt can
be superseded, but that doesn't mean the reconciler will cancel whatever is in
progress. The reconciler is smart enough to let a realization attempt that's
currently preparing things to finish preparing, if that preparation is still
useful. When realization transitions from preparation to application, it checks
back with the reconciler to see if it's permitted to continue; if the attempt
has been superseded, it isn't.

Before any game or plugin mutation, the runner captures a current `PairTarget`,
which carries a `PairTargetIncarnationLease`. Every mutation is admitted against
that target and lease. This prevents us from applying changes to the wrong
game object if the target changes during realization.

Owned objects add another dimension. Penumbra mod paths for pets, minions,
mounts, and fashion accessories live in the player's temporary Penumbra
collection, so Penumbra state remains player-owned.
`PairOwnedObjectSyncCoordinator` routes owned-object Glamourer and Customize+
fields to one `PairOwnedObjectHandler` per supported `ObjectKind`. Each handler
retains its desired data while that object is absent and applies it when the
correct object appears. If the slot changes, cleanup of the old binding
completes before the new one is allowed to apply.

Finally, cleanup is part of realization, not an afterthought. A
`PairPenumbraSession` owns the temporary collection and its assignment, while
`PairIntegrationEffectReceipts` records non-Penumbra effects Lightless actually
applied. When cleanup is required - for example, on pause, blacklisting,
compatibility suspension, or handler retirement - `PairCleanupQuiescenceGate`
first stops new mutations and waits for admitted work to finish. Cleanup can
then restore only the external plugin state this handler owned. A pause or
target replacement may retain the Penumbra collection for reuse; terminal
handler retirement releases the collection and its assignment.

Visibility loss by itself is lighter-weight. It cancels current work, retires
the target incarnation, and cleans owned-object bindings, but `PairManager` may
retain the now-dormant `PairHandler` and its Penumbra session briefly in case the
player returns. If it does not return, ordinary runtime retirement performs the
full cleanup.

So realization is another desired/current reconciler, but with more gates:
prepare effective desired state, apply it to the current targets, acknowledge
only what succeeded, and clean up before those targets or lifetimes are reused.

## Intoner Layout Sharing

Intoner works differently than regular character data sync. We're sharing
furniture and objects, not a character appearance. It has its own publishing
and receiving pipeline, though it uses the same file upload/download mechanics.

A **layout snapshot** is the content of a layout at the time it was published:
objects, locations, collections, and mod file references. A **publication** is
the server-side listing. Each user and each syncshell can have one publication.
Editing and publishing again gives the publication a new snapshot.

Publishing starts with `IntonerLayoutPublisher`, which asks Intoner to build
content from a saved layout. Intoner knows which objects and collections belong
to it, and which files those collections need. Lightless makes that content
portable: game paths stay game paths, while local file paths become BLAKE3
hashes. The snapshot uses those references, rather than the file contents
thesmelves. Those files go through the usual uploader before the publication is
committed.

The first publication is explicit. That links the local saved layout to the
publication. `IntonerLayoutAutoPublisher` watches for edits and publishes after
a 3s debounce. Publishing always works with a server revision, to avoid
silently overwriting a publication from someone else (like another mod of the
same syncshell).

The server stores snapshots, similar to MCDOs. It enforces a variety of limits
(and file size quotas) against snapshots.

On the receiving side, the **catalog** contains "which layouts can I see, and
which am I subscribed to already?". It's a list of summaries and saved
subscription choices. `IntonerLayoutCatalogService` maintains that view,
refreshing entries when the server reports changes.

`IntonerLayoutReceivePolicy` combines those subscriptions with pair and
syncshell membership, pauses, and blacklisting to decide which layouts to load.
Visiblity, online/offline, and location aren't factors. For location, Intoner
itself handles knowing if a location is subject to a layout.

Leaving or being kicked from a syncshell removes its subscription on the server.
The updated catalog will be missing that subscription, so the receive policy will
unload it.

Incoming changes get a short debounce period, mostly because someone could
update the same publication across multiple publications (e.g. pair and
syncshell both). Debounce gives those a chance to arrive together, though it
isn't guaranteed, just best-effort to avoid flickering in most cases. Explicit
actions (like clicking subscribe) bypass debounce entirely.

`IntonerLayoutPreparer` is responsible for downloading snapshots and their mod
files. It fills in receiver-local paths and returns a layout 100% ready to
pass to Intoner. This is also where file cache leases are maintained, to avoid
files disappearing from cache while they're still needed.

`IntonerLayoutCoordinator` handles actually loading/installing layouts. This
includes deduping layouts, so being subscribed to the same layout via personal
and syncshell doesn't result in multiple copies of the same furniture.

The coordinator installs prepared layouts as a Lightless-owned temporary source
in Intoner. Intoner does the rest. Note that an installed layout doesn't mean
it affects the current location. And, further, Intoner can report failures
even if a source is installed.

As with character realization, the coordinator keeps working towards desired
state. While a replacement downloads, the old source can stay installed. Failed
preparation doesn't replace it with half a layout. And an unknown catalog entry
during a refresh or reconnect isn't an instruction to remove an accepted source.
Confirmed unsubscription or ineligibility is different: once no activation still
needs the installation, the coordinator removes its temporary source and releases
its file leases. Throughout all of this, Lightless only cleans up what it owns.
