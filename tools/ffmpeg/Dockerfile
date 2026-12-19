FROM debian:bookworm@sha256:d74df7598108a173a621eda4d58a2adbf850b2d9a9d81bc2cca1a6c21174a880
RUN apt-get update && apt-get install -y --no-install-recommends build-essential gcc-aarch64-linux-gnu g++-aarch64-linux-gnu gcc-mingw-w64-x86-64 g++-mingw-w64-x86-64 pkg-config nasm ca-certificates python3 xz-utils && rm -rf /var/lib/apt/lists/*
WORKDIR /build
