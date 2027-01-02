# 管理後台的單一映像：Vue 靜態檔由 ASP.NET Core 提供。設定與憑證都在執行時掛入，不打包進映像。
FROM node:24-alpine@sha256:deb5d6677935319519001805859a80efb24b45a7e9e291f574809f3b938eba6f AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY frontend ./
# 型別檢查包含測試，其中一項會讀取後端的能力清單。
COPY backend/CueEchoes.Api/Ntfy/capabilities /src/backend/CueEchoes.Api/Ntfy/capabilities
COPY tests/contract/permission-cases.json /src/tests/contract/permission-cases.json
# 通知範例頁與測試共用的資料。
COPY examples/notifications /src/examples/notifications
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine@sha256:044eb0d119adb0b9f8a2a9ad039742d61aa70ff17a8e9d67648464250da0193e AS backend
WORKDIR /src
COPY global.json ./
COPY backend/Directory.Build.props backend/
COPY backend/CueEchoes.Api/CueEchoes.Api.csproj backend/CueEchoes.Api/packages.lock.json backend/CueEchoes.Api/
RUN dotnet restore backend/CueEchoes.Api --locked-mode
COPY backend/CueEchoes.Api backend/CueEchoes.Api
COPY examples/notifications/ce-proxmox.yml examples/notifications/ce-cloudflare.yml examples/notifications/
COPY --from=frontend /src/backend/CueEchoes.Api/wwwroot backend/CueEchoes.Api/wwwroot
# 顯示在總覽的版本。建置環境沒有 .git，要由外部傳入；沒有傳入時總覽顯示無法辨識。
ARG CUEECHOES_VERSION=
RUN dotnet publish backend/CueEchoes.Api --configuration Release --no-restore --output /app -p:UseAppHost=false "-p:CueEchoesVersion=$CUEECHOES_VERSION"

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine@sha256:9dd98219c969bce690111b002347724bbcb903c4604ec3bd09b452ed640b816a
WORKDIR /app
# 資料與金鑰分開保存。新的資料卷會沿用這裡的擁有者與權限。
RUN install -d -o "$APP_UID" -g "$APP_UID" -m 0700 /data /keys
COPY --from=backend /app ./
# 報表以台北日曆切日；精簡執行映像沒有時區資料。
COPY --from=backend /usr/share/zoneinfo/Asia/Taipei /usr/share/zoneinfo/Asia/Taipei
ENV Database__Path=/data/admin.db \
    DataProtection__Path=/keys \
    Admin__PasswordFile=/run/secrets/admin-password \
    Ntfy__TokenFile=/run/secrets/ntfy-token \
    TestNotifications__PublisherTokenFile=/run/secrets/test-publisher-token \
    TestNotifications__SubscriberTokenFile=/run/secrets/test-subscriber-token
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "CueEchoes.Api.dll"]
