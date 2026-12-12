/// For tests of Mac-only behavior, which still build and skip on Linux.
#if os(macOS)
let isMac = true
#else
let isMac = false
#endif
