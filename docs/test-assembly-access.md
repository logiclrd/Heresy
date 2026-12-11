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

Prefer direct calls, typed casts, and named members over reflective access
to already accessible internals. A private member is a different boundary:
do not change its accessibility merely to remove reflection. Tests of
metadata, generated IL, deliberate private-state invariants, and inaccessible
UI implementation details may still use reflection. Keep the test's original
assertions and observable semantics when replacing reflection.

CI compiles the complete solution in Debug and runs the complete automated
suite in Release, along with the existing publication/native-runtime checks.
Release remains authoritative for the realtime allocation tests.
