.PHONY: up build test smoke down
ARCH = $(shell docker version --format '{{.Server.Arch}}')

up: build
	python3 -m src.tools.init
	docker compose up --build --wait

build:
	CGO_ENABLED=0 GOOS=linux GOARCH=$(ARCH) go build -trimpath -ldflags="-s -w" -o .local/bin/imap ./src/server

test:
	go vet ./...
	go test -race ./...
	dotnet build src/bridge -c Release

smoke:
	python3 -m tests.python.smoke

down:
	docker compose down

.PHONY: live stop-live
live: build
	dotnet build src/bridge -c Release
	python3 -m src.tools.init --live
	docker compose -f compose.live.yaml up --build --wait

stop-live:
	docker compose -f compose.live.yaml down

.PHONY: integration
integration: build
	dotnet build src/bridge -c Release
	docker compose -f compose.live.yaml build
	python3 -m tests.python.integration

.PHONY: test-data verify-data
test-data: build
	dotnet build src/bridge -c Release
	python3 -m src.tools.init --test-data
	python3 -m src.tools.testdata dotnet src/bridge/bin/Release/net10.0/Bridge.dll --test-data-check
	docker compose -f compose.testdata.yaml up --build --wait
	python3 -m src.tools.testdata dotnet src/bridge/bin/Release/net10.0/Bridge.dll --test-data

verify-data:
	python3 -m src.tools.verify_testdata

.PHONY: audit-test-data
audit-test-data:
	python3 -m src.tools.testdata dotnet run --project src/bridge -c Release -- --audit-test-data

.PHONY: desktop-image
desktop-image: build
	docker build --load -f Dockerfile.desktop -t olk15-imap-server:production .

.PHONY: test-pst integration-pst
test-pst:
	dotnet run --project tests/Pst -c Release

integration-pst: build test-pst
	python3 tests/Pst/integration.py

.PHONY: test-multi-reader
test-multi-reader: build
	dotnet build src/bridge -c Release
	dotnet build tests/Pst -c Release
	docker compose -f compose.live.yaml build
	python3 -m tests.python.test_multi_reader

.PHONY: test-external-pst
test-external-pst: build
	dotnet build tests/Pst -c Release
	docker compose -f compose.live.yaml build
	python3 -m tests.Pst.external "$(PST_FIXTURE)"
