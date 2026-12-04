# syntax=docker/dockerfile:1

# Builds the static UI and serves it with nginx (unprivileged, port 8080).
# The image serves the UI only: /api is routed to the Foreman API by the reverse
# proxy in front, so UI and API share one origin.

FROM node:22-alpine AS build
RUN corepack enable && corepack prepare pnpm@10.28.1 --activate
WORKDIR /src
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
RUN pnpm install --frozen-lockfile
COPY . .
RUN pnpm lint && pnpm build

FROM nginxinc/nginx-unprivileged:1.27-alpine AS final
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /src/dist /usr/share/nginx/html
EXPOSE 8080
