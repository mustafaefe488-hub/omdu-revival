# Third-party notices

## trumank/omdu-hook (MIT)

The UWorld::Listen re-implementation in src/hooks.cpp is a C++ port of https://github.com/trumank/omdu-hook.

```
Copyright (c) 2024 Truman Kilen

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
```

## MinHook (BSD 2-Clause), third_party/minhook

https://github.com/TsudaKageyu/minhook (commit 6c159f4e551edaff1bc00b4dd267fa53bfabca74). Licence: third_party/minhook/LICENSE.txt

## Project Rechained (GPL-3.0)

No code, tables, offsets or byte patterns from Project Rechained are included. Fact reuse only: Rechained
patches five `WorldInfo.NetMode == NM_Standalone` checks in SpitfireGame.upk on disk for its host. We located
the same comparisons in the decompressed upk, recorded the names of the functions that contain them (the
default NetModePatchFunctions list), and patch them in memory with our own generic bytecode matcher.
