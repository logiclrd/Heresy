# Test assembly access

Production projects declare friend test assemblies explicitly with SDK-style
`InternalsVisibleTo` items. Assembly names are the SDK defaults (project
names); the projects are not strong-name signed. Do not add public API
solely for testing or duplicate the SDK-generated attributes in source.

| Production project | Friend test assemblies |
| --- | --- |
| Heresy.Core | Heresy.Tests.Core |
| Heresy.Render | Heresy.Tests.Render, Heresy.Tests.Playback |
| Heresy.Render.File | Heresy.Tests.Render.File |
| Heresy.Scripting | Heresy.Tests.Scripting |
| Heresy.Playback | Heresy.Tests.Playback |
| Heresy.UserInterface | Heresy.Tests.UserInterface |
| Heresy | Heresy.Tests.UserInterface |

The existing Render-to-Playback test relationship is retained, as Playback
integration tests exercise the rendering engine. The desktop host also
grants access to its directly referencing UserInterface test assembly.
There is no dedicated SDL test assembly; do not grant access indiscriminately
to all transitive dependencies. Add another explicit relationship when a
specific integration-test need justifies it.

Prefer strongly typed access over reflection used solely to circumvent
accessibility, including member accessibility. Apply the following rules:

- An internal readonly field is acceptable for observing an existing value or
  obtaining a control reference. Using the control's ordinary properties,
  events and commands to exercise editor behavior is not raw state injection.
- Keep mutable implementation fields private. If tests need to inspect them,
  prefer a typed internal getter, with no setter. Do not expose a mutable
  collection merely to provide an inspection path if a read-only view suffices.
- For deliberate internal state manipulation, expose a narrowly scoped internal
  method with a descriptive name, normally ending in `ForTesting`. Preserve
  the precise state injection that the test needs. It need not validate, repair,
  notify, or refresh if the purpose is to test those behaviors separately or
  deliberately create an invalid state. Do not introduce generic field-name
  setters or make mutable fields writable by the whole assembly.
- Use existing production operations directly when they express the required
  behavior. A private operation or nested type may become internal where this
  supports direct, meaningful tests without exposing arbitrary writes.
- Keep intentional metadata and generated-IL reflection, including assertions
  about a member that must not exist. Migrate ordinary accessibility workarounds
  incrementally, retaining all original assertions and observable semantics.

For example, `SetPlaybackSnapshotForTesting` injects a synthetic snapshot
without dispatching a transport notification, updating the generation guard,
or refreshing the indicator. Tests call the ordinary update operation when
appropriate. The scheduler's boundary-injection method similarly changes only
the callback under test. Both backing fields remain private.

CI compiles the complete solution in Debug and runs the complete automated
suite in Release, along with the existing publication/native-runtime checks.
Release remains authoritative for the realtime allocation tests.
