import { defineConfig } from "vite";

export default defineConfig({
  publicDir: false,
  server: {
    host: "127.0.0.1",
    proxy: {
      "/api": { target: "http://127.0.0.1:5348", configure: proxy => proxy.on("proxyReq", request => {
        request.setHeader("Host", "127.0.0.1:5348");
        if (request.hasHeader("Origin")) request.setHeader("Origin", "http://127.0.0.1:5348");
      }) },
      "/logo": { target: "http://127.0.0.1:5348", changeOrigin: true }
    }
  },
  build: { outDir: "wwwroot", emptyOutDir: true }
});
