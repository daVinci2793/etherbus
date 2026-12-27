# Third-party notices

EtherBus is licensed under the GNU General Public License v3.0 (see `LICENSE`). It is a fork and modified continuation of [USBAnywhere](https://github.com/oscarlosu-lab/USBAnywhere) and [USBAnywhere-Android](https://github.com/oscarlosu-lab/USBAnywhere-Android):

- Copyright (c) 2024-2025 SnakeFoxu (`oscarlosu-lab`)
- Copyright (c) 2025-2026 EtherBus Contributors

The table lists the licenses for bundled components, external dependencies, and artwork used in the README.

| Component | Version | License | Where it appears |
|---|---|---|---|
| usbip-win2 (`usbip.exe`, `libusbip.dll`, `resources.dll`, `drivers/usbip2_*`) | 0.9.8.1 | BSD-2-Clause | Windows packages |
| HIDMaestro (`HIDMaestro.Core.dll`) | 2.4.2 | MIT | Windows packages |
| WPF-UI (`WPF-UI`, `WPF-UI.Abstractions`) | 4.3.0 | MIT | Windows desktop UI |
| .NET runtime and base class libraries | 10.x | MIT | Windows packages (self-contained); Linux packages use the installed `dotnet-runtime-10.0` |
| `Microsoft.Extensions.*` and `System.*` packages (`Hosting`, `Hosting.Systemd`, `Hosting.WindowsServices`, `Logging`, `DependencyInjection`, `Configuration`, `Diagnostics`, `Options`, `Primitives`, `DiagnosticSource`, `EventLog`, `ServiceProcess`) | 10.0.x / 11.0.0 | MIT | Windows and Linux packages |
| OpenTelemetry .NET (`OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`) | 1.22.0 | Apache-2.0 | Windows and Linux packages |
| USB ID Repository (`usb.ids`) | 2026.11.25 | GPL-2.0-or-later or BSD-3-Clause (project statement at http://www.linux-usb.org/usb-ids.html; EtherBus uses the BSD-3-Clause option) | Windows packages |
| Microsoft Visual C++ 2015-2022 Redistributable (x64) | downloaded by Setup.exe | Microsoft Software License Terms (provided by Microsoft with `VC_redist.x64.exe`) | Windows Setup.exe only |
| "Get it on Obtainium" badge (`docs/assets/badges/get-it-on-obtainium.png`, Copyright ImranR98 / Obtainium contributors; padding trimmed 2026-12) | Obtainium `main` | GPL-3.0 (same text as `LICENSE`) | README only; not in any package |

Sources and provenance for the vendored usbip-win2 binaries are recorded in `windows/vendor/usbip-win2/PROVENANCE.md`. Upstream source repositories:

- usbip-win2: https://github.com/vadimgrn/usbip-win2
- HIDMaestro: https://github.com/hifihedgehog/HIDMaestro
- WPF-UI: https://github.com/lepoco/wpfui
- .NET: https://github.com/dotnet/runtime
- OpenTelemetry .NET: https://github.com/open-telemetry/opentelemetry-dotnet
- Obtainium (badge artwork): https://github.com/ImranR98/Obtainium/tree/main/assets/graphics

## BSD 2-Clause License (usbip-win2)

Copyright (c) 2021-2026, Vadym Hrynchyshyn <vadimgrn@gmail.com>

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## BSD 3-Clause License (USB ID Repository, `usb.ids`)

The Linux USB ID Repository states at http://www.linux-usb.org/usb-ids.html that it is available under the terms of either the GNU General Public License (version 2 or later) or the 3-clause BSD License. The `usb.ids` file header carries no license text, and the GitHub mirror https://github.com/usbids/usbids ships a GPL-3.0 `LICENSE` file that differs from the project page. EtherBus redistributes `usb.ids` under the 3-clause BSD option, which is compatible with the EtherBus GPLv3 license. The project page names no copyright holder, so none is listed here; the file is maintained by Stephen J. Gowdy and contributors.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## MIT License (HIDMaestro, WPF-UI, .NET, Microsoft.Extensions.*)

Copyright (c) 2026 HIDMaestro Contributors (HIDMaestro)
Copyright (c) 2021-2025 Leszek Pomianowski and WPF UI Contributors (WPF-UI)
Copyright (c) .NET Foundation and Contributors (.NET runtime, Microsoft.Extensions.*)

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## Apache License 2.0 (OpenTelemetry .NET)

Copyright The OpenTelemetry Authors

```text
                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS
```

## Android app libraries

The Android app resolves the libraries below on its `releaseRuntimeClasspath` (`gradlew :app:dependencies --configuration releaseRuntimeClasspath`). Every artifact declares the Apache License, Version 2.0 in its POM, and the full text is reproduced in the section above. R8 shrinking may remove unused parts of these libraries from the release APK. POM-only BOM artifacts (Compose BOM, kotlinx coroutines BOM, kotlinx serialization BOM) contain no code and are omitted. A plain-text copy of this section ships in the APK as `assets/third_party_notices.txt`.

| Library | Version | License | Link |
|---|---|---|---|
| AndroidX Activity (`activity`, `activity-compose`, `activity-ktx`) | 1.13.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/activity |
| AndroidX Annotation (`annotation`, `annotation-jvm`) | 1.9.1 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/annotation |
| AndroidX Annotation Experimental | 1.4.1 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/annotation |
| AndroidX Arch Core (`core-common`, `core-runtime`) | 2.2.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/arch-core |
| AndroidX Autofill | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/autofill |
| AndroidX Collection (`collection`, `collection-jvm`, `collection-ktx`) | 1.5.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/collection |
| AndroidX Compose Animation (`animation`, `animation-core`) | 1.10.6 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-animation |
| AndroidX Compose Foundation (`foundation`, `foundation-layout`) | 1.10.6 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-foundation |
| AndroidX Compose Material Icons (`material-icons-core`, `material-icons-extended`) | 1.7.8 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-material |
| AndroidX Compose Material Ripple | 1.10.6 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-material |
| AndroidX Compose Material3 | 1.4.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-material3 |
| AndroidX Compose Runtime (`runtime`, `runtime-annotation`, `runtime-retain`, `runtime-saveable`) | 1.10.6 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-runtime |
| AndroidX Compose UI (`ui`, `ui-geometry`, `ui-graphics`, `ui-text`, `ui-tooling-preview`, `ui-unit`, `ui-util`) | 1.10.6 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/compose-ui |
| AndroidX Concurrent Futures | 1.1.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/concurrent |
| AndroidX Core (`core`, `core-ktx`) | 1.18.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/core |
| AndroidX Core ViewTree | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/core |
| AndroidX CustomView PoolingContainer | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/customview |
| AndroidX DocumentFile | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/documentfile |
| AndroidX DynamicAnimation | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/dynamicanimation |
| AndroidX Emoji2 | 1.4.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/emoji2 |
| AndroidX Graphics Path | 1.0.1 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/graphics |
| AndroidX Interpolator | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/interpolator |
| AndroidX Legacy Support Core Utils | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/legacy |
| AndroidX Lifecycle (`lifecycle-common`, `lifecycle-livedata`, `lifecycle-process`, `lifecycle-runtime`, `lifecycle-viewmodel` and their `-ktx`, `-compose`, `-savedstate`, `-core` variants) | 2.10.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/lifecycle |
| AndroidX Loader | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/loader |
| AndroidX LocalBroadcastManager | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/localbroadcastmanager |
| AndroidX NavigationEvent (`navigationevent`, `navigationevent-compose`) | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/navigationevent |
| AndroidX Print | 1.0.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/print |
| AndroidX ProfileInstaller | 1.4.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/profileinstaller |
| AndroidX SavedState (`savedstate`, `savedstate-compose`, `savedstate-ktx`) | 1.4.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/savedstate |
| AndroidX Startup Runtime | 1.1.1 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/startup |
| AndroidX Tracing | 1.2.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/tracing |
| AndroidX Transition | 1.6.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/transition |
| AndroidX VersionedParcelable | 1.1.1 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/versionedparcelable |
| AndroidX Window (`window`, `window-core`) | 1.5.0 | Apache-2.0 | https://developer.android.com/jetpack/androidx/releases/window |
| Guava ListenableFuture (`com.google.guava:listenablefuture`) | 1.0 | Apache-2.0 | https://github.com/google/guava |
| JetBrains Annotations | 23.0.0 | Apache-2.0 | https://github.com/JetBrains/java-annotations |
| Kotlin Standard Library (`kotlin-stdlib`, `kotlin-stdlib-common`) | 2.4.21 | Apache-2.0 | https://github.com/JetBrains/kotlin |
| kotlinx.coroutines (`kotlinx-coroutines-core`, `kotlinx-coroutines-android`) | 1.9.0 | Apache-2.0 | https://github.com/Kotlin/kotlinx.coroutines |
| kotlinx.serialization (`kotlinx-serialization-core`) | 1.7.3 | Apache-2.0 | https://github.com/Kotlin/kotlinx.serialization |
| JSpecify | 1.0.0 | Apache-2.0 | https://github.com/jspecify/jspecify |

The Apache License, Version 2.0 applies to every library above. Its full text appears under "Apache License 2.0 (OpenTelemetry .NET)" earlier in this file. The copyright holders are the respective authors named in each project's source repository (The Android Open Source Project, JetBrains s.r.o. and Kotlin contributors, Google Inc., and the JSpecify authors).
