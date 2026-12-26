using EasyCon.Script.Bytecode;

namespace EasyCon.Tests.Bytecode;

[TestFixture]
public sealed class EcsContainerFrameTests
{
    static EcxImage ImageWithFrame(int slots) => new()
    {
        Modules = ["main"],
        Functions =
        [
            new EcsFunction
            {
                Name = "work",
                Module = "lib/util",
                NSlots = slots,
                Instructions = [new EcsInstruction(EcsOpcode.Ret0, 0, 0)],
            },
        ],
    };

    [TestCase(0)]
    [TestCase(EcsRegisters.MaxRegisters)]
    public void WriteImage_DefaultAcceptsFrameBoundaries(int slots)
    {
        EcxImage restored = EcsContainer.ReadImage(EcsContainer.WriteImage(ImageWithFrame(slots)));
        Assert.That(restored.Functions.Single().NSlots, Is.EqualTo(slots));
    }

    [TestCase(-1)]
    [TestCase(EcsRegisters.MaxRegisters + 1)]
    public void WriteImage_DefaultReportsInvalidFrameBeforeProjectingInstructions(int slots)
    {
        EcxImage image = ImageWithFrame(slots);
        EcsFunction function = image.Functions.Single();
        function.Instructions = [new EcsInstruction(EcsOpcode.Ret, EcsRegisters.MaxRegisters, 0)];

        BytecodeException error = Assert.Throws<BytecodeException>(() => EcsContainer.WriteImage(image))!;
        BytecodeDiagnostic diagnostic = error.Diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.FunctionContext, Is.SameAs(function));
            Assert.That(diagnostic.Instruction, Is.EqualTo(-1));
            Assert.That(diagnostic.Message, Does.Contain("lib/util").And.Contain("work"));
            Assert.That(diagnostic.Message, Does.Contain($"{slots} 槽").And.Contain($"0–{EcsRegisters.MaxRegisters} 槽"));
        });
    }

    [Test]
    public void WriteImage_ExplicitBudgetCanBeLowerThanMcuDefault()
    {
        BytecodeException error = Assert.Throws<BytecodeException>(() =>
            EcsContainer.WriteImage(ImageWithFrame(5), maxSlots: 4))!;
        Assert.That(error.Diagnostics.Single().Message, Does.Contain("0–4 槽"));
    }

    [Test]
    public void WriteImage_LargestExplicitBudgetFitsTheFrameField()
    {
        byte[] bytes = EcsContainer.WriteImage(ImageWithFrame(ushort.MaxValue), maxSlots: ushort.MaxValue);
        Assert.That(EcsContainer.ReadImage(bytes).Functions.Single().NSlots, Is.EqualTo((int)ushort.MaxValue));

        BytecodeException error = Assert.Throws<BytecodeException>(() =>
            EcsContainer.WriteImage(ImageWithFrame(ushort.MaxValue + 1), maxSlots: ushort.MaxValue))!;
        Assert.That(error.Diagnostics.Single().Message, Does.Contain("65536 槽").And.Contain("0–65535 槽"));
    }

    [TestCase(-1)]
    [TestCase(ushort.MaxValue + 1)]
    public void WriteImage_RejectsInvalidBudget(int maxSlots)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            EcsContainer.WriteImage(ImageWithFrame(0), maxSlots: maxSlots))!;
        Assert.That(error.ParamName, Is.EqualTo(nameof(maxSlots)));
    }

    [Test]
    public void WriteImage_ExplicitBudgetKeepsInstructionLimitsAndReportsTheFailingInstruction()
    {
        EcxImage image = ImageWithFrame(EcsRegisters.MaxRegisters + 1);
        EcsFunction function = image.Functions.Single();
        function.Instructions =
        [
            new EcsInstruction(EcsOpcode.Nop, 0, 0),
            new EcsInstruction(EcsOpcode.Ret, EcsRegisters.MaxRegisters, 0),
        ];

        BytecodeException error = Assert.Throws<BytecodeException>(() =>
            EcsContainer.WriteImage(image, maxSlots: function.NSlots))!;
        BytecodeDiagnostic diagnostic = error.Diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.FunctionContext, Is.SameAs(function));
            Assert.That(diagnostic.Instruction, Is.EqualTo(1));
            Assert.That(diagnostic.Message, Does.Contain("槽位越界"));
        });
    }

    [Test]
    public void WriteModule_KeepsItsOwnFrameBudget()
    {
        const int slots = EcsRegisters.MaxRegisters + 1;
        EcxImage image = ImageWithFrame(slots);
        ModuleArtifact module = new()
        {
            Name = "lib/util",
            Functions = image.Functions,
            Pool = new ModulePool(),
            Imports = [],
            Exports = [],
            Globals = [],
            Natives = [],
            Structs = [],
            ILNames = [],
        };

        Assert.That(EcsContainer.WriteImage(image, maxSlots: slots), Is.Not.Empty);
        BytecodeException error = Assert.Throws<BytecodeException>(() => EcsContainer.WriteModule(module))!;
        Assert.That(error.Diagnostics.Single().Message, Does.Contain("ECM1 模块缓存").And.Contain($"0–{EcsRegisters.MaxRegisters} 槽"));
    }
}