# daprMQ

- A simple Queue implementation for JSON payloads
- Choose from either gauranteed FIFO consumers, or competing consumers (FIFO not gauranteed!)
- Bring your own control loop to process the queue, or use the built-in HTTP Sink to drive messages to an endpoint.

## Quick Start (Requires docker compose and Mac OS ARM64 )

Clone and start with Docker
```bash
git clone https://github.com/olitomlinson/dapr-mq.git

cd dapr-mq

docker-compose up
```

### Explore the API capabilities of DaprMQ via the bundled Dashboard

[http://localhost:9000](http://localhost:9000)

![alt text](/docs/dash2.png)


### Call the Queue APIs directly

This is as simple as it gets. Use `enqueue` to add a message to the Queue. Use `dequeue` to dequeue a message in your processing loop.

```bash
# Enqueue a message to the queue with priority 1
curl -X POST http://localhost:8002/queue/my-queue/enqueue \
  -H "Content-Type: application/json" \
  -d '{ "items": [{ "item": { "task": "first" }, "priority": 1 }] }'

# Enqueue a message to the same queue, with priority 0
curl -X POST http://localhost:8002/queue/my-queue/enqueue \
  -H "Content-Type: application/json" \
  -d '{ "items": [{ "item": { "task": "second"}, "priority": 0 }] }'

# Dequeue a message...
curl -X POST "http://localhost:8002/queue/my-queue/dequeue"
# {
#  "items": [
#    {
#      "item": {
#        "task": "second"
#      },
#      "priority": 0
#    }
#  ]
# }

# Dequeue a message...
curl -X POST "http://localhost:8002/queue/my-queue/dequeue"
# {
#  "items": [
#    {
#      "item": {
#        "task": "first"
#      },
#      "priority": 1
#    }
#  ]
# }
```

### Enable a HTTP Sink

If you don't require a specialist control loop to pull messages from the Queue, you can use the built-in HTTP Sink that will automatically forward messages to any HTTP endpoint. 

The HTTP Sink will obey several configurable parameters, such as Lock TTL, Polling Interval, and Max Concurrency, allowing you to fine-tune the throughput and latency.

```bash
curl -X POST 'http://localhost:8002/queue/my-queue/sink/http/register' \
  -H 'Content-Type: application/json' \
  -d '{
        "url": "http://my-wiremock-container:8090/api/message-reciever",
        "maxConcurrency": 5,
        "LockTtlSeconds" : 30,
        "PollingIntervalSeconds": 5
      }'
```

### Responding to a HTTP Request delivered by the HTTP Sink

The `url` that is called by the HTTP Sink **MUST** respond with one of following Status Codes
 - `200 OK` - The HTTP Sink will automically Ack the message
 - `202 Accepted` - The HTTP Sink will NOT automatically Ack the message - You have taken responsibility to complete the message by calling either `/acknowledge` or `/dead-letter` on the Queue.
 - `4xx` / `5xx` - The HTTP sink will take no action (No-op). The message will expire naturally via the `LockTtlSeconds` parameter, and then become available again for delivery at some point in the future.


### Run integration tests

```bash
./build-and-test.sh --enable-logs --queue-id my-unique-test-run
```

**See [docs/QUICKSTART.md](docs/QUICKSTART.md) for complete setup instructions and examples.**

## What's in the box?

This API provides a ready-to-use queue abstraction:

- **It just works!**: Two endpoints to get started (`Enqueue`, `Dequeue`) - that's it.
- **Priority Support**: Route urgent messages ahead of normal ones (0 = highest priority, default: 1).
- **Flexible API**: Use via a HTTP API, gRPC API, or direct via Dapr Actor SDK (JavaScript, Python, Java, Dotnet, Go)
- **Acknowledgements / at-least-once delivery**: Consumers can optionally specify that `Dequeue` requires a follow-on `Ack` - If the `Ack` is not received within a timeout period, the message is made available at the next `Dequeue`.
- **Bulk Enqueue & Bulk Dequeue**: Atomic operations for enqueuing and dequeuing many items, for best throughput.
- **Competing Consumers**: Have many dequeue operations concurrently in a traditional competing consumer pattern. This requires the use of Acknowledgements. **FIFO is not gauranteed when using competing consumers.**
- **Dead-lettering**: When using Acknowledgements, you can call `/dead-letter` to move the poison message to a dedicated deadletter queue, allowing subsequent `dequeue` operations to continue
- **On-Demand**: Queues are created on-demand at the time of first `Dequeue` or `Enqueue`, there is no need to create them AOT.
- **Scalable**: Built on top of Dapr Virtual Actors, giving out-of-the-box High Availability and Horizontal scaling.
- **Persistent**: Backed by any Dapr state store (PostgreSQL, Redis, Cosmos DB, etc.)

Perfect for task scheduling, message buffering, event sourcing, or any scenario where you need ordered, priority-based processing with strict transactional guarantees.

## Comparing with Kafka at high-level

Kafka is excellent for high-throughput streaming workloads, but it relies on **partitions** to maintain ordering.

In multi-tenant systems this can introduce the **noisy neighbour problem** where one tenant blocks a partition and delays others.

daprMQ takes a different approach:

| Feature | Kafka | daprMQ |
|-------|------|------|
| Ordering | Per partition | Per queue |
| Priority | No native support | Built-in |
| Dead-letter | Application managed | Built-in |
| Multi-tenant isolation | Partition sharing | Per-tenant queue |

## Comparing with Kafka (going deeper)

- Kafka guarantees in-order processing of Topics via Partitions, which works incredibly well for high-throughput, single-tenant usecases. However, Partition-based technologies do not flex well to support in-order processing of multi-tenant shared-process systems. It's common that one Partition becomes blocked (due to one or more tenants saturating the partition), causing indefinite delays to other tenants that may be further in the tail in the back of the Partition. This creates what is is known as a Noisy Neighbor problem, and predictable Quality of Service becomes hard to deliver. Increasing the number of Partitions can alleviate the statistical likelihood of Noisy Neighbors, however it can never fully solve it unless number of tenants is less than the number of Partitions. Partitions are heavy weight constructs in Kafka and there are practical limits to how many partitions can run on a single broker ([Ask Chat GPT about the theoretical & practical limits of Kafka Partitions](https://chatgpt.com/share/69aef195-b104-8008-bf40-4b281a430f44))

  **Ultimately, daprMQ is not bound by partition-based architecture. Queues in this solution are extremely cheap and lightweight (unlike Kafka Topics). This means that rather than having a multi-tenant Topic, you can have discrete Queues for each tenant and sub-tenant process. These queues can be as short-lived or as long-lived as you like. If you have an event-based system where you must act on a specific tenant, then you can go straight to the tenanted-queue in question and just `Dequeue` it until its empty.**. 

- Kafka has no native concept of a dead-letter queue, which is a very reasonable position given that Kafka is rooted as a Streaming technology. This forces Application developers to implement their own Dead-lettering mechanism, which is often an after thought. In Kafka, Application Developers will typically choose to drop messages to keep the Partition unblocked, or continually retry the message, without advancing the offset. As described above, blocking Partitions is considered bad for a multi-tenant system, so this drives Application Developers into an awkward problem-space where there are no good practical solution when handling a poison-message, other than relax the in-order guarantees which may be easier said than done, or very quickly patch problematic consumers to handle a poison message.

  **In this regard, daprMQ operates more like a transactional message broker, than a streaming solution. As there are no Partitions, there is no risk of a single queue blocking the progress of another queue the system. daprMQ has a first-class deadletter capability, so that messages can transactionally be moved to a holding queue. (As of now, only messages that have been Dequeued with a required Acknowledgement operation can be moved to the Dead-letter queue)**

- Kafka has no built-in concept of priority messaging, which once again, is very reasonable position given it is a Streaming technology built ontop of Partitions. There are several strategies to accomplish a priority messaging concept, but they are not lightweight. e.g. Building ones own priority system atop of Kafka Topics, or repartitioning the streams with middleware etc.

  **Each daprMQ has a virtually-unlimited amount of sub-queues which represent priority. Messages are by default enqueued into a Priority 1 sub-queue, but the range is from 0 - 2,147,483,647. Application Developers have complete control over the priority when *Enqueuing* a message.**

## Roadmap

### Done

- [x] **Bulk Enqueue**: Write many messages to a queue in one atomic operation.
- [x] **Bulk Dequeue**: Dequeue many message from a queue in one atomic operation.
- [x] **Competing Consumers**: Experimental project (requires Bulk Enqueue and Bulk Dequeue as a pre-requisite)
- [x] **Large message support**: large messages are already possible, but large messages can be optionally stored in a dedicated binary store and not in the transaction store of the queue. 
- [x] **Optimised large message support**: large messages stream through the Dapr Binary Store (1.19) rather than being buffered in memory.
- [x] **Pub Sub**: When publishing to a single Topic, dapr-mq can fan-out to N other independent Subscriber Queues. 
- [x] **Message Deduplication**: Messages with a non-unique Idempotency Key will be deduplicated within a time-window since first-occurrence.
- [x] **Sessions**: Claim exclusive, leased ownership of an ordered sub-group (session) within a queue, modeled on Azure Service Bus sessions — different sessions on the same queue can be consumed in parallel while each preserves strict FIFO order internally.
- [x] **Language SDKs (.NET, TypeScript, Python, Java, Go)**: `sdks/dotnet/`, `sdks/typescript/`, `sdks/python/`, `sdks/java/`, `sdks/go/` — each a managed client with `SessionQueueConsumer`, a multi-session gRPC streaming consume loop that buffers messages and relays them to your handler push-based, so you don't hand-roll session leasing/heartbeating yourself. See [docs/CLIENT_SDK.md](docs/CLIENT_SDK.md).

### To-do

- [ ] **Multi-tenant API surface**: Ensure all queues operations can be scoped to a first-class `Tenant ID`. Stretch to JWT validation.
- [ ] **Queue Purge**: Remove all messages from a queue.
- [ ] **Max Retries / Automatic Dead-lettering**: When calling Dequeue With Acknowledgements, if a message is dequeued N number of times without Acknowledgement, the message will be deemed poisonous, and automatically moved to the Deadletter queue.
- [ ] **Dead-letter Forwarding**: Send a HTTP notification to any endpoint when a dead-letter message has been produced. Useful for alerting Operators, and triggering automated healing routines that sit external to the system.
- [ ] **Priority Delete**: Delete a priority sub-queue in one operation.
- [ ] **Scheduled Enqueue**: A message can be enqueued to the front of any sub-queue, at a future scheduled time (Requires Message Receipts feature)
- [ ] **Message revocation**: A message can be removed from the queue, regardless of its position (Requires Message Receipts feature)
- [ ] **Rate-limit**: Enqueue and Dequeue operations are protected with a per queue rate-limiter.
- [ ] **Qoutas**: Queues are governed by Enqueue and Dequeue qouates per minute/hour/day.
- [ ] **Queue capacity limit**: Prevent Enqueues until queue length drops below a capacity limit.
- [ ] **Queue reorder functions**: Reorder a queue based on a field within the Json.
- [ ] **Message functions**: Before a Dequeue is about to occur, call a HTTP endpoint with the message payload and replace message payload with the HTTP response.
- [ ] **Message TTL**: After a message has been in the queue for longer than the target ttl, drop it or send it to the dlq.
- [ ] **Message Receipts**: on successful publish, return a unique receipt id which encodes the segment, and maybe even position
- [ ] **Visibility timeout auto-heartbeat**: Consumer-side keepalive that automatically calls Extend Lock on an in-flight message, so long-running handlers don't need to manage lock extension manually.
- [ ] **Long-polling Dequeue**: Dequeue can optionally hold the request open until a message is available or a timeout elapses, instead of requiring the client to poll on an interval.
- [ ] **Queue depth / consumer lag metrics**: Expose Prometheus/OpenTelemetry metrics for queue depth, lock counts, and consumer lag per queue and priority.
- [ ] **Backoff-on-nack**: When a locked message fails to be acknowledged, delay how soon it becomes visible for re-delivery using an exponential (or configurable) backoff, distinct from Scheduled Enqueue.
- [ ] **Bulk Acknowledge**: Acknowledge many locked messages from a Dequeue With Acknowledgement in one atomic operation, mirroring Bulk Enqueue and Bulk Dequeue.


## Use Cases

- **Task Queues**: Background job processing with priority levels
- **Message Buffering**: Temporary storage between microservices
- **Event Sourcing**: Store events for ordered replay
- **Workload Distribution**: Route tasks to priority-based worker pools

## Why the Dapr dependency?

This project leverages two Dapr building blocks, Dapr **Actors** and Dapr **State Store**. With a future dependency on Dapr **Jobs** Building Block.

Dapr Virtual Actors are key architectural focus, and each Queue is represented by one Dapr Virtual Actor.

Virtual Actors come with built-in **horizontal scaling** and node rebalancing, turn-based **single-threaded concurrency model** and a **Key Value sub-system**, which is essentially a write-thru cache to a persistent store. 

The persistent Store can be any number of stores supported by the Dapr OSS project (most notably, Postgres, Redis, MySql, MS-SQL, MongoDb, Oracle, DnyamoDb, CosmosDb)

Dapr Actors are extremely lightweight. Therefore hundreds of thousands of them can be active in-memory keeping the latencies of `Enqueue` and `Dequeue` operations as low as possible. 

Each `Enqueue` or `Dequeue` operation will create just a single transactional operation to the underlying persistent store, and often times will be a just 2 database operations in that transaction. 

You can consider this project to be IO bound more than cpu or memory bound, as IO with the underlying store is the most significant contributor to overall E2E operation time.

Actors will remain in memory while they are being used. However, after a configurable period of inactivity an Actor becomes eligible for deactivation, and will be deactivated without dataloss.

A theoretically unbounded number actors can exist in a deacivated state in persistent storage. Making any operation on a deactivated Actor will cause it to hydrate into memory and become active & usable. The Actor lifecycle happens transparently and is handled by the Dapr runtime, and is highly optimised for low-latency.

OSS Dapr language SDKs can interoperate **directly** with the Actors in this project, or interoperation can be achieved via an opinionated API server that is exposed over both HTTP and GRPC, which is recommended as a starting point.

### Architecture Overview

Each actor instance uses a **segmented queue architecture** where large queues are split into fixed-size segments (default: 100 items). This prevents memory/network bottlenecks when queues grow large.

State is stored as: `queue_0_seg_0`, `queue_0_seg_1`, `queue_1_seg_0`, etc., plus a `metadata` map with segment pointers. Dequeue operations drain from priority 0 completely before moving to priority 1, and so on.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for technical details.

## Performance

Every client SDK runs the same performance profiles through its public API, against a Testcontainers stack that matches production (3-node Dapr scheduler HA, optionally N API replicas behind a load balancer). One report compares the SDKs side by side. See [sdks/testing/PERFORMANCE_TESTS.md](sdks/testing/PERFORMANCE_TESTS.md).

- **pr scale:** small, runs on every PR and nightly ([perf.yml](.github/workflows/perf.yml)).
- **extreme scale:** concurrency ramps to 256 workers and large session drains, run by hand ([perf-extreme.yml](.github/workflows/perf-extreme.yml)).

The latest report is `report.html` on the [`perf-results`](https://github.com/olitomlinson/dapr-mq/tree/perf-results) branch, and every workflow run uploads it as the `perf-report` artifact. Locally: `./build-and-test.sh --skip-tests && ./run-perf-test.sh --suite pr`, then open `perf-results/report.html`.

**Time Complexity:**
- `Enqueue`: O(1) amortized append operation
- `Dequeue()`: O(k) where k = number of priority levels with items
  - Scans priorities 0 → N to find first item (O(k))
  - Removes 1 item from front of segment (O(1))

**Space Complexity:**
- O(n) where n = total items in queue
- **Segmented storage** (v4.0+): Max 100 items loaded per operation (vs entire queue)

**I/O Operations:**
- Enqueue: 2 state store operations (segment + metadata)
- Dequeue: 2 state store operations (segment + metadata)

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for optimization strategies.

## Documentation [COMING SOON!]

- **[Quick Start Guide](docs/QUICKSTART.md)** - Get running in minutes
- **[API Reference](docs/API_REFERENCE.md)** - Complete method documentation
- **[Architecture](docs/ARCHITECTURE.md)** - How it works under the hood
- **[Adding a Binary Store](docs/BINARY_STORE.md)** - How to add object storage for large payloads to a Helm installation
- **[Tuning guide](docs/TUNING.md)** - Helm values for limits, sizes and capacity, and when to change them
- **[Client SDKs](docs/CLIENT_SDK.md)** - .NET, TypeScript, Python, Java and Go clients (`sdks/`), incl. the managed `SessionQueueConsumer`
- **[Examples](examples/)** - Code samples and patterns

## Requirements

- Dapr 1.19.0+
- A Dapr-supported state store (PostgreSQL, Redis, Cosmos DB, etc.)
- .NET 10.0+ (if using the Dapr Actor SDK for direct access)

## Contributing

Contributions welcome! Please fork the repository, create a feature branch, add tests, and submit a pull request.

See [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines (if available), or just open an issue to discuss your ideas.

## 📄 Licensing

daprMQ is distributed under the Elastic License 2.0 (ELv2) with additional limitations.

The client SDKs under [`sdks/`](./sdks) (.NET, Go, Java, Python, TypeScript) are licensed under the
[Apache License 2.0](./sdks/go/LICENSE), so applications can depend on them without restriction.

### ✅ What you can do for free

You are free to use daprMQ:

- In development and testing environments  
- In **production for internal use**  
- Within your organisation without restriction  
- Modify the source code for internal purposes  

### ❌ What requires a commercial license

You must obtain a commercial license if you:

- Offer daprMQ as a **hosted or managed service (SaaS)**  
- Sell or distribute daprMQ as part of a **commercial product**  
- Build a **competing product or service** using daprMQ  
- Embed daprMQ as a **core feature** in a commercial offering  

### 🤝 Commercial Licensing

If your use case falls outside the free usage terms, a commercial license is required.

📧 Contact: oliverjamestomlinson@gmail.com

### 🧾 Summary

| Use Case | Permission |
|----------|--------|
| Internal use (including production) | ✅ Free |
| SaaS / hosted offering | ❌ Requires license |
| Competing product | ❌ Requires license |
| Redistribution | ⚠️ Allowed with restrictions |

For full details, see the [LICENSE](./LICENSE.md) file.

## Support

- **Issues**: [GitHub Issue Tracker](https://github.com/olitomlinson/dapr-mq/issues)
- **Docs**: [docs.dapr.io](https://docs.dapr.io/)
