# prism.dll - screen-reader output on Windows 10 and later

Prism 0.18.4 (github.com/ethindp/prism, MPL-2.0), not built here: the official release's own. prism-windows-x64.zip from
the v0.18.4 release (published 2026-11-17 by prism-release-bot from the project's CI), SHA-256
623ab4d0efb00d0cd278ed9e6c79c96b60951d285bf2ba8524ce4b718d003520, the digest GitHub publishes for it. From that zip:
prism.dll is dynamic\release\bin\prism.dll (SHA-256 adbe41d4c01435b3093c57b72c3e337394348d7c40ec4d22b98d9e29cc149697),
and NOTICE and LICENSES\ are its own (Prism's licence is LICENSES\prism\mpl-2.0.txt).

The release has the legacy backends (so System Access and Window-Eyes are there, as they were with Tolk) and the GDK
speech backend; RemSound uses only screen readers. The C runtime is linked statically, so no Visual C++ Redistributable is
needed. Prism needs Windows 10: on Windows 7 and 8 RemSound keeps Tolk (tolk\). The zip's tolk.dll is Prism's Tolk
compatibility shim, not Tolk, and must never go beside the exe.

Update:

    gh release download v0.18.4 --repo ethindp/prism --pattern prism-windows-x64.zip
    gh api repos/ethindp/prism/releases/tags/v0.18.4 --jq ".assets[] | select(.name==\"prism-windows-x64.zip\") | .digest"

then check the zip's SHA-256 against that digest and copy dynamic\release\bin\prism.dll, NOTICE and LICENSES\ from it here.
