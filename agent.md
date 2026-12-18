# 自動提交與推送

完成本專案的變更並驗證後，將本次任務的變更提交到 Git，並自動推送至 [huang1988pioneer/AutoSignMiniMax](https://github.com/huang1988pioneer/AutoSignMiniMax) 的 `main` 分支。使用者另有指定時，依該次指示執行。

提交前用 `git diff --cached` 核對暫存內容，只納入本次任務的檔案或修改區塊。推送成功後，在回覆附上 GitHub 提交連結。

## 自動發布

每次完成本專案的自動提交並成功推送後，除非使用者另有指定，依遠端最新的穩定版本標籤遞增修訂號（例如 `v1.0.5` 到 `v1.0.6`），在本次提交建立並推送新標籤，觸發 Release desktop app 工作流程。若該提交已有版本標籤，沿用該標籤。不得覆寫既有標籤。確認 GitHub Release 已發布且包含四個平台套件後，在回覆附上發布連結。
