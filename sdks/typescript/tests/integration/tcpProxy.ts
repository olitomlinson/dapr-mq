import net from "node:net";

/**
 * Forwards a local port to the server so a test can break or silently cut every open connection without
 * restarting a container, which would re-map its host ports.
 */
export class TcpProxy {
  accepted = 0;
  private readonly sockets = new Set<net.Socket>();
  /** Connections up to this one have gone silent. */
  private silentTo = 0;
  private readonly server: net.Server;

  /** target is where new connections go. */
  constructor(public target: string) {
    this.server = net.createServer((inbound) => {
      const colon = this.target.lastIndexOf(":");
      const outbound = net.connect(Number(this.target.slice(colon + 1)), this.target.slice(0, colon));
      const connection = ++this.accepted;
      for (const [from, to] of [[inbound, outbound], [outbound, inbound]]) {
        this.sockets.add(from);
        from.on("data", (chunk) => {
          if (connection > this.silentTo) {
            to.write(chunk);
          }
        });
        from.on("close", () => {
          this.sockets.delete(from);
          to.destroy();
        });
        from.on("error", () => {});
      }
    });
  }

  async start(): Promise<string> {
    await new Promise<void>((resolve) => this.server.listen(0, "127.0.0.1", resolve));
    return `127.0.0.1:${(this.server.address() as net.AddressInfo).port}`;
  }

  /** Drops every connection open now; new ones are still accepted. */
  breakConnections(): void {
    for (const s of this.sockets) {
      s.resetAndDestroy();
    }
  }

  /**
   * Discards everything sent either way on the connections open now and closes nothing, as when a node or
   * its network disappears: neither end is told. New connections work.
   */
  goSilent(): void {
    this.silentTo = this.accepted;
  }

  close(): void {
    this.breakConnections();
    this.server.close();
  }
}
