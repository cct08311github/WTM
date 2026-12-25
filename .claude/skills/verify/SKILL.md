---
name: verify
description: WTM fork 完工前的驗證流程。在開 PR、回報任務完成、或宣稱修正有效之前使用。依修改範圍決定要跑哪些層級（build、Core 測試、Admin 測試、ClientApp 建置、E2E smoke），並規定 PR 開出後要確認的檢查與回報格式。
---

# WTM fork 驗證

沒有照本檔執行過，不要說「完成」。指令與 `.github/workflows/` 的 CI 相同；CI 有調整時以 workflow 檔為準，並回頭更新本檔。

## 1. 有改到程式碼就要跑（對應 `ci.yml`）

需要 .NET 10 SDK。

```bash
dotnet restore WalkingTec.Mvvm.sln
dotnet build WalkingTec.Mvvm.sln -c Release --no-restore
dotnet test test/WalkingTec.Mvvm.Core.Test/WalkingTec.Mvvm.Core.Test.csproj -c Release --no-build
dotnet test test/WalkingTec.Mvvm.Admin.Test/WalkingTec.Mvvm.Admin.Test.csproj -c Release --no-build
```

`--no-build` 用的是上一次 build 的結果：改了程式碼之後要先重新 build，否則測到的是舊的組件。

任何一步失敗，就修到通過再往下。不要用關閉警告、略過測試、放寬檢查的方式讓它通過。

## 2. 依修改範圍加跑

| 修改範圍 | 加跑 | 對應 workflow |
|---|---|---|
| `demo/WalkingTec.Mvvm.Vue3Demo/ClientApp/**` | 在該目錄執行 `npm ci`、`npm run build` | `clientapp.yml` |
| FORK.md 第 3 節的 LayUI 受保護路徑、`src/WalkingTec.Mvvm.Mvc/**`、權限與路由、Vue3Demo | E2E smoke（見下） | `e2e-smoke.yml` |

E2E smoke 在本機執行的步驟（Playwright、Chromium）：

```bash
dotnet restore test/WalkingTec.Mvvm.E2E/WalkingTec.Mvvm.E2E.csproj
(cd demo/WalkingTec.Mvvm.Vue3Demo/ClientApp && npm ci && VITE_API_URL="" npm run build -- --outDir dist-e2e)
dotnet build test/WalkingTec.Mvvm.E2E/WalkingTec.Mvvm.E2E.csproj -c Release --no-restore
pwsh test/WalkingTec.Mvvm.E2E/bin/Release/net10.0/playwright.ps1 install --with-deps chromium
dotnet test test/WalkingTec.Mvvm.E2E/WalkingTec.Mvvm.E2E.csproj -c Release --no-build --filter "TestCategory!=nightly"
```

環境無法在本機執行 E2E 時，回報中寫「E2E smoke 由 CI 執行」，並在 PR 開出後依第 4 節確認結果。

## 3. 開 PR 前的檢查

- `git diff --stat origin/dotnet10 -- version.props CHANGELOG.md` 必須沒有輸出。這兩個檔案要與上游逐位元組相同（FORK.md 第 4 節）。
- 有修改上游既有的檔案時，FORK.md 第 6 節的分岔清單要同步更新。
- 行為有變動時，`CHANGELOG.fork.md` 要有對應的記錄。
- 只修改文件時，第 1、2 節可以不跑，但回報中要寫明「只修改文件，未執行 build 與測試」。

## 4. PR 開出後

確認 PR 上的檢查全部通過：`build-test`、`e2e-smoke`、CodeQL 的 `Analyze`（有改到 ClientApp 時還有 `clientapp-build`）。有任何一項失敗或還在執行，就不能回報完成。

## 5. 回報格式

| 層級 | 指令 | 結果 |
|---|---|---|

每個層級一列。結果寫通過、略過、失敗的數量，或「未執行」與原因。只要有一列是失敗，或是應該跑而沒有跑，結論就不能寫「完成」。

## 6. 不屬於驗證的事

打 tag、發佈套件、合併同步上游的 PR 都不是驗證的一部分，先問過維護者再做。
