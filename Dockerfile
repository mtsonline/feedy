# Feedy-Server: ein Go-Programm, Web-App eingebettet. Läuft als Nicht-root ohne Shell.
FROM golang:1.27 AS build
WORKDIR /src
COPY go.mod ./
COPY cmd ./cmd
COPY internal ./internal
COPY web ./web
ARG VERSION=dev
RUN CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -X main.version=${VERSION}" -o /feedy ./cmd/feedy
RUN mkdir /data

FROM gcr.io/distroless/static-debian13:nonroot
LABEL org.opencontainers.image.licenses="Apache-2.0" org.opencontainers.image.source="https://github.com/mtsonline/feedy"
COPY --from=build /feedy /feedy
COPY --from=build --chown=nonroot:nonroot /data /data
COPY LICENSE /LICENSE
EXPOSE 8080
USER nonroot:nonroot
VOLUME /data
HEALTHCHECK NONE
ENTRYPOINT ["/feedy"]
CMD ["serve"]
