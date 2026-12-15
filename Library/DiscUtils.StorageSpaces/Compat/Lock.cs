#if !NET9_0_OR_GREATER
// On earlier targets the same lock statements use Monitor on a private object.
global using Lock = System.Object;
#endif
