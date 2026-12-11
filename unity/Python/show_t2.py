import copy
from unity_env import UnityEnvironment
from test_41 import TASK

t = copy.deepcopy(TASK)
t["template"] = "three_rooms_2"
t.pop("obstacle_1", None)   # three_rooms_2엔 장애물 없음

env = UnityEnvironment()
r = env.reset(t)
d = env.debug_objects()
print("템플릿:", d["template"])
print("물건:", sorted(o["id"] for o in d["objects"]))
env.close()