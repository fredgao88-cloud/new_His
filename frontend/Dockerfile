FROM docker.m.daocloud.io/library/node:22-alpine AS build
WORKDIR /app

RUN npm config set registry https://registry.npmmirror.com && npm install -g pnpm@10
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
RUN pnpm install --no-frozen-lockfile --registry=https://registry.npmmirror.com

COPY . .
RUN pnpm build

FROM nginx:alpine AS runtime
COPY --from=build /app/dist /usr/share/nginx/html
EXPOSE 80
CMD ["nginx", "-g", "daemon off;"]
