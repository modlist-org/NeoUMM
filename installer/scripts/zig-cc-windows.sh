#!/bin/sh
# A C compiler for x86_64-pc-windows-gnu from Linux, for ring's build script: zig cc, without the --target cc-rs adds.
for a; do shift; case "$a" in --target=*) ;; *) set -- "$@" "$a";; esac; done
exec zig cc -target x86_64-windows-gnu "$@"
