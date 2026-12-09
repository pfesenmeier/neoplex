#!/bin/sh
# Runs the test suite. Extra arguments go to `swift test` (for example --filter RPCTests).
#
# With only the Command Line Tools installed (no Xcode), the swift-testing
# macro plugin sits in a subfolder the default build system doesn't search,
# so point the compiler at it.
set -e
plugins="$(dirname "$(xcrun --find swift)")/../lib/swift/host/plugins/testing"
if [ -d "$plugins" ]; then
  exec swift test -Xswiftc -plugin-path -Xswiftc "$plugins" "$@"
fi
exec swift test "$@"
