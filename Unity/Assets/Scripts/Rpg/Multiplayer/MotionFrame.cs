using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EchoCradle.Rpg
{
    /// <summary>Everything one PC moves, about ten times a second. An old one that got lost does not matter.</summary>
    public sealed class MotionFrame
    {
        /// <summary>The time of the world; only the host's counts.</summary>
        public double WorldMinutes;
        public readonly List<BodyMotion> Bodies = new List<BodyMotion>();
        public readonly List<ThingMotion> Things = new List<ThingMotion>();

        public void Clear()
        {
            Bodies.Clear();
            Things.Clear();
        }

        public byte[] Write()
        {
            using (var buffer = new MemoryStream(64 * (Bodies.Count + Things.Count) + 16))
            using (var w = new BinaryWriter(buffer, Encoding.UTF8))
            {
                w.Write(WorldMinutes);
                w.Write((ushort)Bodies.Count);
                foreach (BodyMotion b in Bodies)
                {
                    w.Write(b.Id);
                    w.Write(b.Place ?? "");
                    w.Write(b.X);
                    w.Write(b.Y);
                    w.Write(b.Z);
                    w.Write(b.Yaw);
                    w.Write((byte)b.Gait);
                    w.Write((byte)b.Action);
                    w.Write(b.Target ?? "");
                    w.Write((byte)((b.InTheAir ? 1 : 0) | (b.Lies ? 2 : 0) | (b.MayBeAddressed ? 4 : 0)));
                }
                w.Write((ushort)Things.Count);
                foreach (ThingMotion t in Things)
                {
                    w.Write(t.Place ?? "");
                    w.Write(t.Index);
                    w.Write(t.Name ?? "");
                    w.Write(t.X);
                    w.Write(t.Y);
                    w.Write(t.Z);
                    w.Write(t.TurnX);
                    w.Write(t.TurnY);
                    w.Write(t.TurnZ);
                    w.Write(t.Rests);
                }
                w.Flush();
                return buffer.ToArray();
            }
        }

        public static MotionFrame Read(byte[] bytes)
        {
            using (var r = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8))
            {
                var frame = new MotionFrame { WorldMinutes = r.ReadDouble() };
                for (int i = r.ReadUInt16(); i > 0; i--)
                {
                    var b = new BodyMotion
                    {
                        Id = r.ReadString(), Place = r.ReadString(), X = Number(r), Y = Number(r), Z = Number(r), Yaw = Number(r),
                        Gait = (CharacterMotion.Gait)r.ReadByte(), Action = (NpcAction)r.ReadByte(), Target = r.ReadString()
                    };
                    byte flags = r.ReadByte();
                    (b.InTheAir, b.Lies, b.MayBeAddressed) = ((flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
                    frame.Bodies.Add(b);
                }
                for (int i = r.ReadUInt16(); i > 0; i--)
                    frame.Things.Add(new ThingMotion
                    {
                        Place = r.ReadString(), Index = r.ReadInt32(), Name = r.ReadString(), X = Number(r), Y = Number(r), Z = Number(r),
                        TurnX = Number(r), TurnY = Number(r), TurnZ = Number(r), Rests = r.ReadBoolean()
                    });
                return frame;
            }
        }

        private static float Number(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            return float.IsNaN(value) || float.IsInfinity(value) ? throw new InvalidDataException("A position is not a number.") : value;
        }
    }
}
