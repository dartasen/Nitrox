using Nitrox.Model.Core;
using Nitrox.Model.Packets.Core;
using Nitrox.Model.Platforms.Discovery;
using Nitrox.Server.Subnautica;
using Nitrox.Server.Subnautica.Models.Packets.Core;
using Nitrox.Server.Subnautica.Models.Packets.Processors;
using Nitrox.Test;
using NitroxClient;
using NitroxClient.Communication.Packets.Processors.Core;

namespace Nitrox.Model.Packets.Processors
{
    [TestClass]
    public class PacketProcessorTest
    {
        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null);
            }
        }

        [TestMethod]
        public void ClientPacketProcessorSanity()
        {
            GetLoadableTypes(typeof(ClientAutoFacRegistrar).Assembly)
                                            .Where(p => typeof(IPacketProcessor).IsAssignableFrom(p) && p.IsClass && !p.IsAbstract)
                                            .ToList()
                                            .ForEach(processor =>
                                            {
                                                Assert.IsTrue(processor.IsAssignableTo(typeof(IClientPacketProcessor)), $"{processor} does not implement {nameof(IClientPacketProcessor<>)}!");

                                                // Check constructor availability:
                                                int numCtors = processor.GetConstructors().Length;
                                                Assert.IsTrue(numCtors == 1, $"{processor} should have exactly 1 constructor! (has {numCtors})");
                                            });
        }

        [TestMethod]
        public void ServerPacketProcessorSanity()
        {
            GetLoadableTypes(typeof(Program).Assembly)
                                           .Where(p => typeof(IPacketProcessor).IsAssignableFrom(p) && p.IsClass && !p.IsAbstract)
                                           .ToList()
                                           .ForEach(processor =>
                                           {
                                               Assert.IsTrue(processor.IsAssignableTo(typeof(IAnonPacketProcessor)) || processor.IsAssignableTo(typeof(IAuthPacketProcessor)),
                                                                                           $"{processor} does not implement from any server-sided packet processor interface!");

                                               // Check constructor availability:
                                               int numCtors = processor.GetConstructors().Length;
                                               Assert.IsTrue(numCtors == 1, $"{processor} should have exactly 1 constructor! (has {numCtors})");

                                               // Unable to check parameters, these are defined in PacketHandler.ctor
                                           });
        }

        [TestMethod]
        public void AllPacketsAreHandled()
        {
            List<Type> packetTypes = GetLoadableTypes(typeof(GameInfo).Assembly).ToList();
            packetTypes.AddRange(GetLoadableTypes(typeof(DefaultServerPacketProcessor).Assembly));
            packetTypes = packetTypes.Where(p => typeof(Packet).IsAssignableFrom(p) && p.IsClass && !p.IsAbstract)
                                     .ToList();

            List<Type> abstractProcessorTypes = new();

            abstractProcessorTypes.AddRange(GetLoadableTypes(typeof(IClientPacketProcessor<>).Assembly)
                                            .Where(p => p.IsClass && p.IsAbstract && p.IsAssignableToGenericType(typeof(IClientPacketProcessor<>))));

            abstractProcessorTypes.AddRange(GetLoadableTypes(typeof(IAuthPacketProcessor<>).Assembly)
                                            .Where(p => p.IsClass && p.IsAbstract && (p.IsAssignableToGenericType(typeof(IAuthPacketProcessor<>)) || p.IsAssignableToGenericType(typeof(IAnonPacketProcessor<>)))));

            NitroxServiceLocator.InitializeDependencyContainer(new ClientAutoFacRegistrar(), new TestAutoFacRegistrar());
            NitroxServiceLocator.BeginNewLifetimeScope();

            foreach (Type packet in typeof(Packet).Assembly.GetTypes().Where(p => typeof(Packet).IsAssignableFrom(p) && p.IsClass && !p.IsAbstract).ToList())
            {
                Assert.IsTrue(packetTypes.Contains(packet) || abstractProcessorTypes.Any(genericProcessor =>
                              {
                                  Type processorType = genericProcessor.MakeGenericType(packet);
                                  return NitroxServiceLocator.LocateOptionalService(processorType).HasValue;
                              }), $"Packet of type '{packet}' should have at least one processor.");
            }
        }

        [TestCleanup]
        public void Cleanup()
        {
            NitroxServiceLocator.EndCurrentLifetimeScope();
        }
    }
}
