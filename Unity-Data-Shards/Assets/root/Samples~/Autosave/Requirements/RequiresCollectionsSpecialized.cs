// Compiled only in the Editor, and only to stop the project here when the Autosave sample's dependency is missing:
// the sample's own assembly is skipped then, and a sample that silently does nothing is worse than an error.
#if !PERSISTENCE_HAS_COLLECTIONS_SPECIALIZED
#error The Autosave sample of Unity Data Shards needs com.saesentsessis.unity-collections-specialized 0.4.0 or newer. Add it from OpenUPM (see the sample's README), or delete the imported Autosave sample folder.
#endif
