# prism.dll - screen-reader output on Windows 10 and later

Prism 0.18.4 (github.com/ethindp/prism, tag v0.18.4, commit 2819206318c3e9040f5f5bae840ddff9a40294fb), built
2026-12-19 with Visual Studio Build Tools 2026 (MSVC x64) and the CMake 4.3.1 and Ninja that come with them. MPL-2.0:
LICENSE and NOTICE in this folder, and the licences of what Prism incorporates in LICENSES\.

SHA-256 af90c93c6d30ccb8cc88dab85a0d4c7721f6341c7b690ccdc4919024f6a15cb8

Options: those of Prism's own Windows release (shared, Release, legacy backends on, so System Access and Window-Eyes are
there as they were with Tolk), without the GDK speech backend and the compatibility shims, which RemSound does not use.
The C runtime is linked statically, so no Visual C++ Redistributable is needed. Prism needs Windows 10: on Windows 7 and
8 RemSound keeps Tolk (tolk\).

Rebuild (x64 Native Tools Command Prompt):

    cmake -S prism -B build-prism -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON ^
      -DPRISM_ENABLE_TESTS=OFF -DPRISM_ENABLE_DEMOS=OFF -DPRISM_ENABLE_SHIMS=OFF ^
      -DPRISM_ENABLE_LEGACY_BACKENDS=ON -DPRISM_ENABLE_GDEXTENSION=OFF
    cmake --build build-prism
    copy build-prism\prism.dll prism.dll
