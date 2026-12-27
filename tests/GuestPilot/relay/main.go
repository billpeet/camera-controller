// Loopback-only, authenticated TURN fixture for the simulator browser test.
package main

import (
	"fmt"
	"github.com/pion/turn/v4"
	"net"
	"os"
)

func main() {
	password := os.Getenv("PILOT_LOCAL_PASSWORD")
	if len(password) < 32 {
		panic("missing test credential")
	}
	conn, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		panic(err)
	}
	server, err := turn.NewServer(turn.ServerConfig{
		Realm: "pilot",
		AuthHandler: func(user, realm string, src net.Addr) ([]byte, bool) {
			return turn.GenerateAuthKey(user, realm, password), user == "pilot" && realm == "pilot"
		},
		PacketConnConfigs: []turn.PacketConnConfig{{
			PacketConn: conn,
			RelayAddressGenerator: &turn.RelayAddressGeneratorStatic{
				RelayAddress: net.IPv4(127, 0, 0, 1), Address: "127.0.0.1",
			},
			PermissionHandler: func(addr net.Addr, peer net.IP) bool { return peer.Equal(net.IPv4(127, 0, 0, 1)) },
		}},
	})
	if err != nil {
		panic(err)
	}
	defer server.Close()
	fmt.Println(conn.LocalAddr().String())
	// The parent process owns stdin. A crash also closes the relay.
	var b [1]byte
	os.Stdin.Read(b[:])
}
