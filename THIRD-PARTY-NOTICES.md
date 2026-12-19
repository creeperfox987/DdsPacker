# 第三方组件声明

本项目（DdsPacker）通过 NuGet 引用以下第三方库，各库保持其原有许可证。本项目的
MITNC-1.0 许可证不改变这些依赖各自的授权条款；分发二进制产物时请随附本声明。

| 组件 | NuGet 包 | 版本 | 许可证 |
|---|---|---|---|
| BCnEncoder.NET | `BCnEncoder.NET` | 2.3.0 | MIT |
| CommunityToolkit.HighPerformance | `CommunityToolkit.HighPerformance` | 8.4.0 | MIT |
| ZstdSharp.Port | `ZstdSharp.Port` | 0.8.8 | MIT（绑定 zstd，zstd 为 BSD-3-Clause / GPLv2 双许可） |

## MIT 许可证正文（适用于上述三个库）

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

## 说明

- BCnEncoder.NET：<https://www.nuget.org/packages/BCnEncoder.NET>
- CommunityToolkit.HighPerformance：<https://www.nuget.org/packages/CommunityToolkit.HighPerformance>
- ZstdSharp.Port：<https://www.nuget.org/packages/ZstdSharp.Port>
- zstd 上游：<https://github.com/facebook/zstd>（BSD-3-Clause / GPLv2 双许可）

实际引入的精确版本以 `DdsPacker.csproj` 为准。
