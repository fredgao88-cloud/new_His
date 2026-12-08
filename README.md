# 新 HIS 系统（New HIS）

基于 V0.4 封版开发基线构建的模块化单体医疗信息系统。

## 技术栈
- **后端**：C# / .NET 8 LTS / ASP.NET Core / EF Core + Dapper / PostgreSQL 16+
- **前端**：React / TypeScript / Vite / Ant Design
- **硬件代理**：32 位 x86 本地桌面托盘代理（`127.0.0.1:18180`，独立工程）

## 目录结构
- `backend/`：后端模块化单体解决方案（`NewHis.sln`）
- `frontend/`：前端工作台（React + TypeScript + Vite）
- `tests/`：集成测试、契约测试与端到端回归测试
- `deploy/`：本地化部署配置
- `docs/`：项目专项文档与 ADR

## 本地快速启动
1. 启动 PostgreSQL 16，确保存在 `newhis` 数据库。
2. 执行迁移与种子数据：
   ```powershell
   dotnet run --project backend/NewHis.Migrations
   ```
3. 启动后端 API：
   ```powershell
   dotnet run --project backend/NewHis.Api
   ```
   - Swagger/OpenAPI：`http://localhost:5080/swagger`
   - 健康检查：`http://localhost:5080/health`
4. 启动前端：
   ```powershell
   cd frontend
   pnpm install
   pnpm dev
   ```
   - 前端地址：`http://localhost:5173`
