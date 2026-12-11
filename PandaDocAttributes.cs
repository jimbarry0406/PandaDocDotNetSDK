using System;

namespace PandaDocDotNetSDK
{

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class PandaDocParameterAttribute : Attribute
    {

        public PandaDocParameterAttribute(string location, string name)
        {
            Location = location;
            Name = name;
        }

        public string Location { get; }

        public string Name { get; }

    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class PandaDocOperationAttribute : Attribute
    {

        public PandaDocOperationAttribute(string method, string path)
        {
            Method = method;
            Path = path;
        }

        public string Method { get; }

        public string Path { get; }

    }

}
