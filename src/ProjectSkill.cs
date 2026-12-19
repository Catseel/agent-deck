using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace AgentDeck
{
    // An installed skill lives in the bound profile only. Never load instructions
    // from a repository, or accept connection / publication settings from a pack.
    sealed class ProjectSkill
    {
        public string name;
        public bool enabled;
        public Team team;

        static void Fields(Map data, params string[] allowed)
        {
            Json.Require(data != null && data.Keys.All(k => allowed.Contains(k)), "技能包包含不支持的字段");
        }

        public static ProjectSkill Create(Team current, string json)
        {
            Json.Require(json.Length <= 262144, "技能包过大");
            var data = Json.Read<Map>(json);
            Fields(data, "kind", "version", "name", "agents");
            string name = data.Str("name").Trim();
            Json.Require(data.Str("kind") == "agent-producer.project-skill" && Object.Equals(data.Get("version"), 1)
                && name.Length > 0 && name.Length <= 60 && !name.Any(Char.IsControl), "技能包格式或名称无效");
            var list = data.Get("agents") as IList;
            Json.Require(list != null && list.Count >= 4 && list.Count <= 27, "技能包需要 4 至 27 名成员");
            var next = Json.Read<Team>(Json.Encode(current));
            next.agents.Clear();
            next.sharedWorkspace = true;
            foreach (var item in list)
            {
                var row = item as Map;
                Fields(row, "id", "name", "role", "rules", "testDesigner");
                string id = row.Str("id"), role = row.Str("role");
                Json.Require(!row.ContainsKey("testDesigner") || (role == "developer" && row.Get("testDesigner") is bool),
                    "只有开发成员可负责测试设计");
                var prior = current.agents.SingleOrDefault(a => a.id == id);
                Json.Require(prior == null || prior.role == role, "已有成员的职责类型不能改变");
                if (prior == null && role != "developer") prior = current.agents.SingleOrDefault(a => a.role == role);
                var agent = prior == null ? new Agent() : Json.Read<Agent>(Json.Encode(prior));
                agent.id = id;
                agent.name = row.Str("name");
                agent.role = role;
                agent.rules = row.Str("rules");
                agent.testDesigner = Object.Equals(row.Get("testDesigner"), true);
                next.agents.Add(agent);
            }
            next.Validate();
            return new ProjectSkill { name = name, enabled = true, team = next };
        }
    }
}
