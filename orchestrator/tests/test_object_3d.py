"""Objects vs living subjects: the subject routes ``image_to_3d`` jobs to their role,
the object role runs several jobs at once, and Dust programs stay in their language."""
from __future__ import annotations

import asyncio
import math
import random
import types
from dataclasses import replace

import pytest

from orchestrator.config import ConfigurationError
from orchestrator.pipelines import PipelineCatalog
from orchestrator.service_protocol import BatchSpec, JobSpec, ServiceError
from orchestrator.visual import DUST, VISUAL_PIPELINES
from orchestrator.visual_workers import dust_program
from test_job_graphs import image, mesh
from test_resolution import pipeline
from test_scheduler import rig  # noqa: F401 - fixture
from test_service_visual import finish, runtime

PROGRAM = '''
import math
import random
import sand3d as s3d

def chest(width=1.2, height=0.7):
    parts = [s3d.box(width, 0.6, height, name="body")]
    for index in range(3):
        angle = math.radians(index * 30)
        parts.append(s3d.cylinder(0.05, width, name=f"band{index}", tilt=angle))
    lid = s3d.box(width, 0.6, 0.2 + random.uniform(0, 0.01), name="lid")
    parts.append(lid)
    return s3d.group(parts, label={"kind": "chest", "parts": len(parts)})
'''


def fake_sand3d() -> tuple[types.ModuleType, list]:
    made: list = []
    module = types.ModuleType("sand3d")

    def part(kind):
        def build(*args, **kwargs):
            made.append((kind, args, kwargs))
            return types.SimpleNamespace(kind=kind, name=kwargs.get("name", ""))
        return build

    for name in ("box", "cylinder", "group", "export", "empty_scene"):
        setattr(module, name, part(name))
    module.__all__ = ["box", "cylinder", "group", "export", "empty_scene"]
    module.version = "1.7.0"
    return module, made


# -- protocol -------------------------------------------------------------------

def test_image_to_3d_jobs_name_their_subject():
    spec = JobSpec.parse({"kind": "image_to_3d", "priority": "blocking", "seed": 1,
                          "subject": "object", "input_job": "00000000-0000-4000-8000-000000000000"})
    assert spec.subject == "object"
    for bad in ({}, {"subject": "creature"}, {"subject": None}):
        with pytest.raises(ServiceError) as caught:
            JobSpec.parse({"kind": "image_to_3d", "priority": "blocking", "seed": 1,
                           "input_job": "00000000-0000-4000-8000-000000000000", **bad})
        assert caught.value.code == "INVALID_SPEC"
    for kind, extra in (("image", {"text": "chest"}),
                        ("animate_3d", {"input_job": "00000000-0000-4000-8000-000000000000"})):
        with pytest.raises(ServiceError):
            JobSpec.parse({"kind": kind, "priority": "blocking", "seed": 1,
                           "subject": "living", **extra})


def test_service_refuses_to_animate_an_object_and_routes_subjects():
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        try:
            with pytest.raises(ServiceError) as caught:
                service.submit_batch(BatchSpec.parse({"jobs": [
                    image("a"), mesh("a-mesh", "a", subject="object"),
                    {"ref": "a-rig", "kind": "animate_3d", "priority": "blocking", "seed": 1,
                     "input_job": "a-mesh"}]}))
            assert caught.value.message == "Only a living subject's model can be animated."
            batch = service.submit_batch(BatchSpec.parse({"jobs": [
                image("a"), mesh("a-mesh", "a", subject="object"),
                image("b", seed=2), mesh("b-mesh", "b", seed=2, subject="living")]}))
            jobs = {service.jobs[i].spec.ref: service.jobs[i] for i in batch.job_ids}
            assert jobs["a-mesh"].role == "object_3d" and jobs["a-mesh"].key == "object_3d"
            assert jobs["b-mesh"].role == "image_to_3d"
            service.start_scheduler()
            await service.idle(3)
            assert service.batch_snapshot(batch)["state"] == "succeeded"
            assert sorted(service.facade.subjects) == ["living", "object"]
        finally:
            await finish(service)

    asyncio.run(run())


def test_capabilities_report_one_pipeline_per_subject():
    service = runtime()
    service.diagnostics["planned"].update(object_3d={"pipeline_id": DUST},
                                          image_to_3d={"pipeline_id": "triposg:cuda"})
    kinds = service.capabilities()["kinds"]
    assert "object_3d" not in kinds
    subjects = kinds["image_to_3d"]["subjects"]
    assert subjects["object"]["pipeline_id"] == DUST
    assert subjects["living"]["pipeline_id"] == "triposg:cuda"


# -- parallel slots -------------------------------------------------------------

def test_object_role_runs_its_slots_at_once_and_queues_the_rest(rig):  # noqa: F811
    r = rig({"object_3d": 5, "image_to_3d": 4}, total=24, parallel={"object_3d": 5})
    for index in range(7):
        r.submit(f"object-{index}", "object_3d")
    r.submit("living", "image_to_3d")
    assert r.started() == [f"object-{index}" for index in range(5)] + ["living"]
    assert r.phase("object-5") == ("waiting_resources", {"reason": "model_busy"})
    assert r.admission.status()["active"]["object_3d"] == 5
    r.finish("object-2")
    assert r.started()[-1] == "object-5"
    assert r.phase("object-6") == ("waiting_resources", {"reason": "model_busy"})
    assert r.scheduler.snapshot()["running"]["object_3d"] == [
        "object-0", "object-1", "object-3", "object-4", "object-5"]
    for key in ("object-0", "object-1", "object-3", "object-4", "object-5"):
        r.finish(key)
    assert r.started()[-1] == "object-6"
    # The workspace is charged once: the pipeline's peak covers every slot.
    assert r.hosts["object_3d"].loads == 1


def test_parallel_jobs_is_a_small_positive_integer():
    base = pipeline("fixture", "object_3d")
    assert base.parallel_jobs == 1
    assert replace(base, workload_limits={"parallel_jobs": 5}).parallel_jobs == 5
    for bad in (0, 9, 2.0, True, "5"):
        with pytest.raises(ConfigurationError):
            replace(base, workload_limits={"parallel_jobs": bad})


def test_catalog_offers_dust_for_objects_with_five_slots():
    assert VISUAL_PIPELINES["object_3d"] == (DUST,)
    candidates = {p.id: p for p in PipelineCatalog.default().candidates("object_3d")}
    assert candidates[DUST].parallel_jobs == 5
    assert DUST not in {p.id for p in PipelineCatalog.default().candidates("image_to_3d")}
    assert any("non-commercial" in warning for warning in candidates[DUST].audit_warnings)


# -- the Dust program language ----------------------------------------------------

def test_a_typical_program_runs_on_the_sand3d_verbs():
    module, made = fake_sand3d()
    dust_program.run(dust_program.strip_fence(f"```python\n{PROGRAM}```"), sand3d=module,
                     seed=3)
    assert [kind for kind, _, _ in made] == ["box", "cylinder", "cylinder", "cylinder",
                                             "box", "group"]
    # Seeded: the same program and seed build the same parts.
    again, made_again = fake_sand3d()
    dust_program.run(PROGRAM, sand3d=again, seed=3)
    assert made_again == made


@pytest.mark.parametrize("source", [
    "import os\n",
    "from sand3d import box\n",
    "import sand3d.meshfile\n",
    "def f():\n    import math\n",
    "x = ().__class__\n",
    "x = _secret\n",
    "def f(_x):\n    return 1\n",
    "@staticmethod\ndef f():\n    pass\n",
    "def f(x: int):\n    return x\n",
    "class Part:\n    pass\n",
    "async def f():\n    pass\n",
    "global x\n",
    "lambda: (yield)\n",
    "with open('x') as f:\n    pass\n",
    "x = 1\nx.y = 2\n",
    "x = 1\ndel x\n",
    pytest.param("x = (" * 2000 + ")" * 2000 + "\n", id="nesting"),
    pytest.param("x = 1\n" * 20000, id="size"),
    pytest.param("x = [" + "1, " * 21000 + "]\n", id="nodes"),
])
def test_programs_outside_the_language_are_refused(source):
    with pytest.raises(dust_program.ProgramError):
        dust_program.check(source)
        module, _ = fake_sand3d()
        dust_program.run(source, sand3d=module, seed=0)


@pytest.mark.parametrize("source", [
    "x = open('C:/Windows/win.ini')\n",
    "x = eval('1')\n",
    "x = getattr(1, 'real')\n",
    "x = __import__('os')\n",
    "x = type(1)\n",
    "import math\nx = math.__dict__\n",
    "import numpy\nx = numpy.load('x.npy')\n",
    "import random\nx = random.Random\n",
    "x = '{}'.format(1)\n",
    "import sand3d as s3d\ns3d.export('C:/out.glb')\nimport os\n",
])
def test_escapes_fail_at_check_or_at_run(source):
    module, made = fake_sand3d()
    with pytest.raises((dust_program.ProgramError, NameError, AttributeError, TypeError)):
        dust_program.run(source, sand3d=module, seed=0)
    assert not made


def test_random_math_and_numpy_are_the_pure_parts_only():
    numpy = pytest.importorskip("numpy")
    module, made = fake_sand3d()
    dust_program.run(
        "import math\nimport random\nimport numpy as np\nimport sand3d as s3d\n"
        "points = np.linspace(0, math.pi, 4)\n"
        "for value in points:\n    s3d.box(float(np.sin(value)), random.random(), 1)\n",
        sand3d=module, seed=1, numpy=numpy)
    assert len(made) == 4
    expected = random.Random(1)
    assert [args[1] for _, args, _ in made] == [expected.random() for _ in range(4)]
    assert made[0][1][0] == pytest.approx(math.sin(0.0))
