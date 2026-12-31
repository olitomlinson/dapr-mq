// Package integration runs the Go SDK against a real DaprMQ stack. It starts its own throwaway
// stack with Testcontainers (no docker compose, no pre-existing server), mirroring the .NET fixture
// in server/tests/DaprMQ.IntegrationTests/Infrastructure/DaprTestEnvironment.cs: Postgres, Dapr
// placement + scheduler, the DaprMQ API server and a daprd sidecar on one private network with
// dynamic host ports.
//
// Prerequisite: the API image must exist locally - build it with `./build-and-test.sh --skip-tests`
// from the repo root (default tag daprmq-api:test, override with DAPRMQ_API_IMAGE).
package integration

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"testing"
	"time"

	"github.com/moby/moby/api/types/container"
	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
	"github.com/testcontainers/testcontainers-go"
	"github.com/testcontainers/testcontainers-go/network"
	"github.com/testcontainers/testcontainers-go/wait"
)

const (
	daprVersion      = "1.19.1"
	postgresPassword = "test_password"
	startupTimeout   = 90 * time.Second
)

var (
	httpURL     string
	grpcAddress string

	// startGateway adds a gateway (and sidecar) in front of the stack's API server, which hosts the
	// actors, and returns it with its gRPC address.
	startGateway func(ctx context.Context) (gateway testcontainers.Container, address string, err error)
)

func TestMain(m *testing.M) {
	if exec.Command("docker", "info").Run() != nil {
		fmt.Println("SKIP: Docker daemon not available")
		os.Exit(0)
	}
	apiImage := os.Getenv("DAPRMQ_API_IMAGE")
	if apiImage == "" {
		apiImage = "daprmq-api:test"
	}
	if exec.Command("docker", "image", "inspect", apiImage).Run() != nil {
		fmt.Printf("FAIL: Docker image %s not found - run ./build-and-test.sh --skip-tests from the repo root first.\n", apiImage)
		os.Exit(1)
	}

	stop, err := startStack(context.Background(), apiImage)
	if err != nil {
		fmt.Println("FAIL: starting the DaprMQ stack:", err)
		stop()
		os.Exit(1)
	}
	code := m.Run()
	stop()
	os.Exit(code)
}

func startStack(ctx context.Context, apiImage string) (stop func(), err error) {
	var containers []testcontainers.Container
	var nw *testcontainers.DockerNetwork
	stop = func() {
		for i := len(containers) - 1; i >= 0; i-- {
			_ = containers[i].Terminate(context.Background())
		}
		if nw != nil {
			_ = nw.Remove(context.Background())
		}
	}

	nw, err = network.New(ctx)
	if err != nil {
		return stop, err
	}
	start := func(alias string, req testcontainers.ContainerRequest) (testcontainers.Container, error) {
		req.Networks = []string{nw.Name}
		req.NetworkAliases = map[string][]string{nw.Name: {alias}}
		c, err := testcontainers.GenericContainer(ctx, testcontainers.GenericContainerRequest{ContainerRequest: req, Started: true})
		if c != nil {
			containers = append(containers, c)
		}
		if err != nil {
			return nil, fmt.Errorf("%s: %w", alias, err)
		}
		return c, nil
	}

	schedulerDir, err := worldWritableDir("daprmq-scheduler-")
	if err != nil {
		return stop, err
	}
	_, thisFile, _, _ := runtime.Caller(0)
	componentsDir := filepath.Join(filepath.Dir(thisFile), "../../../server/tests/DaprMQ.IntegrationTests/dapr-components")
	// The Binary Store component (binarystore.azure.blobstorage against Azurite), kept apart from
	// dapr-components; without it, items over DAPRMQ_INLINE_MAX_BYTES fail to enqueue.
	blobStoreDir := filepath.Join(filepath.Dir(thisFile), "../../../server/tests/DaprMQ.IntegrationTests/dapr-blobstore")

	if _, err := start("postgres-db", testcontainers.ContainerRequest{
		Image: "mirror.gcr.io/library/postgres:16.2-alpine",
		Env:   map[string]string{"POSTGRES_DB": "actor_state", "POSTGRES_USER": "postgres", "POSTGRES_PASSWORD": postgresPassword},
		WaitingFor: wait.ForExec([]string{"pg_isready", "-U", "postgres", "-d", "actor_state"}).
			WithStartupTimeout(startupTimeout),
	}); err != nil {
		return stop, err
	}
	// The sidecar's binarystore component creates its blob container at init.
	if _, err := start("azurite", testcontainers.ContainerRequest{
		Image:        "mcr.microsoft.com/azure-storage/azurite:3.37.0",
		Cmd:          []string{"azurite-blob", "--blobHost", "0.0.0.0", "--blobPort", "10000", "--skipApiVersionCheck", "--loose"},
		ExposedPorts: []string{"10000/tcp"},
		WaitingFor:   wait.ForListeningPort("10000/tcp").WithStartupTimeout(startupTimeout),
	}); err != nil {
		return stop, err
	}
	if _, err := start("dapr-placement", testcontainers.ContainerRequest{
		Image: "ghcr.io/dapr/dapr:" + daprVersion,
		Cmd:   []string{"./placement", "-port", "50005"},
	}); err != nil {
		return stop, err
	}
	if _, err := start("dapr-scheduler", testcontainers.ContainerRequest{
		Image: "ghcr.io/dapr/dapr:" + daprVersion,
		Cmd:   []string{"./scheduler", "--port", "50006", "--log-level", "info", "--etcd-data-dir", "/data/dapr-scheduler"},
		HostConfigModifier: func(hc *container.HostConfig) {
			hc.Binds = append(hc.Binds, schedulerDir+":/data/dapr-scheduler:rw")
		},
	}); err != nil {
		return stop, err
	}
	time.Sleep(2 * time.Second) // placement/scheduler have no health probe exposed to us; same grace period as the .NET fixture

	api, err := start("api-server", testcontainers.ContainerRequest{
		Image:        apiImage,
		ExposedPorts: []string{"5000/tcp", "5001/tcp"},
		Env: map[string]string{
			"ASPNETCORE_URLS":            "http://+:5000",
			"REGISTER_ACTORS":            "true",
			"DAPR_HTTP_ENDPOINT":         "http://dapr-sidecar:3500",
			"DAPR_GRPC_ENDPOINT":         "http://dapr-sidecar:50001",
			"Logging__LogLevel__Default": "Warning",
			"QUEUE_ACTOR_TYPE_NAME":      "QueueActor",
			"HTTP_SINK_ACTOR_TYPE_NAME":  "HttpSinkActor",
			// Lets the E- tests use a time to live short enough to expire within a test.
			"DAPRMQ_MIN_EXPIRY_TTL_SECONDS": "1",
		},
	})
	if err != nil {
		return stop, err
	}
	startSidecar := func(alias, appID, appAlias string) error {
		_, err := start(alias, testcontainers.ContainerRequest{
			Image: "ghcr.io/dapr/daprd:" + daprVersion,
			Cmd: []string{
				"./daprd", "--app-id", appID, "--app-channel-address", appAlias, "--app-port", "5000",
				"--dapr-http-port", "3500", "--dapr-grpc-port", "50001",
				"--placement-host-address", "dapr-placement:50005", "--scheduler-host-address", "dapr-scheduler:50006",
				"--resources-path", "/tmp/dapr-components", "--resources-path", "/tmp/dapr-blobstore",
				"--config", "/tmp/dapr-components/config.yml",
				// Same as the Helm chart: Dapr's 4Mi default rejects a large segment save.
				"--max-body-size", "16Mi",
				"--log-level", "info",
			},
			HostConfigModifier: func(hc *container.HostConfig) {
				hc.Binds = append(hc.Binds, componentsDir+":/tmp/dapr-components:ro", blobStoreDir+":/tmp/dapr-blobstore:ro")
			},
		})
		return err
	}
	if err := startSidecar("dapr-sidecar", "daprmq-api", "api-server"); err != nil {
		return stop, err
	}

	gateways := 0
	startGateway = func(ctx context.Context) (testcontainers.Container, string, error) {
		gateways++
		alias := fmt.Sprintf("gateway-%d", gateways)
		sidecar := alias + "-sidecar"
		gateway, err := start(alias, testcontainers.ContainerRequest{
			Image:        apiImage,
			ExposedPorts: []string{"5000/tcp", "5001/tcp"},
			Env: map[string]string{
				"ASPNETCORE_URLS":           "http://+:5000",
				"REGISTER_ACTORS":           "false",
				"WORKER_APP_ID":             "daprmq-api",
				"DAPR_HTTP_ENDPOINT":        "http://" + sidecar + ":3500",
				"DAPR_GRPC_ENDPOINT":        "http://" + sidecar + ":50001",
				"QUEUE_ACTOR_TYPE_NAME":     "QueueActor",
				"HTTP_SINK_ACTOR_TYPE_NAME": "HttpSinkActor",
			},
		})
		if err != nil {
			return nil, "", err
		}
		if err := startSidecar(sidecar, "daprmq-gateway", alias); err != nil {
			return nil, "", err
		}
		health, err := gateway.PortEndpoint(ctx, "5000/tcp", "http")
		if err != nil {
			return nil, "", err
		}
		if err := waitForHealthy(health + "/health/operations"); err != nil {
			return nil, "", err
		}
		address, err := gateway.PortEndpoint(ctx, "5001/tcp", "")
		return gateway, address, err
	}

	host, err := api.Host(ctx)
	if err != nil {
		return stop, err
	}
	httpPort, err := api.MappedPort(ctx, "5000/tcp")
	if err != nil {
		return stop, err
	}
	grpcPort, err := api.MappedPort(ctx, "5001/tcp")
	if err != nil {
		return stop, err
	}
	httpURL = fmt.Sprintf("http://%s:%s", host, httpPort.Port())
	grpcAddress = fmt.Sprintf("%s:%s", host, grpcPort.Port())

	// The daprmq.DaprMQ.operations signal over HTTP: queue operations can be served. Doesn't
	// write anything, unlike a probe enqueue.
	return stop, waitForHealthy(httpURL + "/health/operations")
}

func waitForHealthy(url string) error {
	deadline := time.Now().Add(startupTimeout)
	for {
		resp, err := http.Get(url)
		if err == nil {
			resp.Body.Close()
			if resp.StatusCode == http.StatusOK {
				return nil
			}
		}
		if time.Now().After(deadline) {
			return fmt.Errorf("DaprMQ API + sidecar not ready after %s (last error: %v)", startupTimeout, err)
		}
		time.Sleep(500 * time.Millisecond)
	}
}

func worldWritableDir(prefix string) (string, error) {
	dir, err := os.MkdirTemp("", prefix)
	if err != nil {
		return "", err
	}
	return dir, os.Chmod(dir, 0o777)
}

func newClient(t *testing.T, options *daprmq.ClientOptions) *daprmq.Client {
	t.Helper()
	c, err := daprmq.NewClient(httpURL, grpcAddress, options)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = c.Close() })
	return c
}

func newQueueID() string {
	b := make([]byte, 16)
	_, _ = rand.Read(b)
	return "go-it-" + hex.EncodeToString(b)
}

// jsonText is v marshalled to JSON, for an item's Text.
func jsonText(v any) string {
	b, err := json.Marshal(v)
	if err != nil {
		panic(err)
	}
	return string(b)
}
