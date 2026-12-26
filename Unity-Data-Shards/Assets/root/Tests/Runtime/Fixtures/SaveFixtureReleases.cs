using Saesentsessis.Persistence.Tests.Fixtures;

// One line per release whose save fixtures are committed in Fixtures~/<version> (next to this file:
// SaveFixtureGenerator looks for the folder beside the file that declares the attribute).
// SaveFixtureGenerator (SaveFixtureGenerator.dll, source in SaveFixtureGenerator~) turns each into a byte
// block and index entries of SaveFixtureData at compile time, and a declared release without files fails
// the compile. A release is never removed: if a deliberate format break makes its saves unreadable, its
// tests assert the refusal. Saves before 0.6.0 are out of scope (decided 2026-12-09).
[assembly: SaveFixtureRelease("0.6.0")]
[assembly: SaveFixtureRelease("0.7.0")]
[assembly: SaveFixtureRelease("0.7.1")]
[assembly: SaveFixtureRelease("0.8.0")]
