using System.Text;
using LogicCuteGuy.OpenWorld.Udon;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class LinkTests
    {
        private GameObject _go;

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_go);

        private OpenWorldLink Make(string key)
        {
            _go = new GameObject("Link");
            var link = _go.AddComponent<OpenWorldLink>();
            link.key = key;
            return link;
        }

        [Test]
        public void Sha256AndHmac_MatchKnownVectors()
        {
            var link = Make("Jefe");
            Assert.AreEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", link._Sha256Hex(Encoding.UTF8.GetBytes("abc")));
            Assert.AreEqual("c2a908d98f5df987ade41b5fce213067efbcc21ef2240212a41e54b5e7c28ae5", link._Sha256Hex(Encoding.UTF8.GetBytes(new string('a', 200))), "multi-block");
            Assert.AreEqual("5bdcc146bf60754e", link._Mac("what do ya want for nothing?"), "RFC 4231 case 2");

            Object.DestroyImmediate(_go);
            Assert.AreEqual("d849e93bb3ac1ff0", Make(new string('k', 100))._Mac(new string('x', 130)), "key longer than a block");

            // Same line the Rust host's test checks, so world and server agree.
            Object.DestroyImmediate(_go);
            Assert.AreEqual("e4017a464dde155a", Make("test-key-0123456789")._Mac("k3F9xQ2a 1 edit eyJ4Ijo0LCJuYW1lIjoiw5xuw68ifQ"));
        }
    }
}
