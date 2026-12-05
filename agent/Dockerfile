# The voice agent worker. Node 24 runs the TypeScript directly, so there is no build step. Secrets come
# from the host's settings, never the image: see .env.example for what it needs.
FROM node:24-slim

# LiveKit's native SDK checks TLS against the system CA bundle, which slim images leave out. Without
# it the agent accepts each call but cannot connect to the room ("failed to retrieve region info").
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates \
    && rm -rf /var/lib/apt/lists/*

# LiveKit Cloud runs agents as an unprivileged user, as its own templates do.
RUN useradd --uid 10001 --create-home --shell /usr/sbin/nologin appuser

WORKDIR /app
ENV NODE_ENV=production
COPY package.json package-lock.json ./
RUN npm ci --omit=dev
COPY src ./src

# The turn detector's model, fetched now so the first call does not wait for it.
RUN node src/main.ts download-files

USER appuser
CMD ["node", "src/main.ts", "start"]
