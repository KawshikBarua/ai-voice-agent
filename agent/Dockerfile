# The voice agent worker. Node 24 runs the TypeScript directly, so there is no build step. Secrets come
# from the host's settings, never the image: see .env.example for what it needs.
FROM node:24-slim

WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev
COPY src ./src

# The turn detector's model, fetched now so the first call does not wait for it.
RUN node src/main.ts download-files

CMD ["node", "src/main.ts", "start"]
