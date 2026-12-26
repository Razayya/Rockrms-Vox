namespace com.razayya.ProjectManagement.SystemGuid
{
    public static class EntityType
    {
        public const string LOCK_PROJECT_EVENT = "B6F0C7A2-3D1E-4B58-9A47-61E2D5C08F13";

        // BlueBoxMoon Project Management
        public const string BBM_PROJECT_ASSIGNMENT_CHANGED_TRIGGER = "2F8C1D5B-4A63-4E78-B19D-6C2E5F8A3D47";

        // Rock core
        public const string ENTITY_CHANGE_TRIGGER = "0E20FF62-7B75-4FCC-8A77-1E62850136F5";
    }

    public static class Attribute
    {
        /// <summary>Global attribute: the project types whose projects are locked to their own people.</summary>
        public const string LOCKED_PROJECT_TYPES = "C2A9E4D1-58B7-4F06-8C3E-0D7B19F6A254";

        /// <summary>Global attribute: whether files on every project are limited to the people who can view it.</summary>
        public const string LOCK_ALL_PROJECT_FILES = "7D3B5E82-46C1-4F9A-A05D-B8E21C674F39";
    }

    public static class AutomationTrigger
    {
        public const string PROJECT_SAVED = "8E41B3F7-0C6A-4D92-A5B8-27F3C9D1E604";
        public const string PROJECT_ASSIGNEES_CHANGED = "D70A52C6-9E1B-4387-B64F-F18C3A0E7D25";
        public const string PROJECT_FILE_ATTACHED = "4B7E19C3-5D82-4A6F-90E1-C36A8F2D5B07";
    }

    public static class AutomationEvent
    {
        public const string PROJECT_SAVED_LOCK = "31C8F6E9-A274-4B0D-9D51-5E6B80C7F3A2";
        public const string PROJECT_ASSIGNEES_CHANGED_LOCK = "9B25D0E4-71FC-4A68-8E03-C4A7F2B9D816";
        public const string PROJECT_FILE_ATTACHED_LOCK = "E2086DAF-1C47-4395-B7F8-7D90A4C35E1B";
    }

    public static class ServiceJob
    {
        public const string CHECK_PROJECT_LOCKS = "F4E7A918-2B6D-4C35-9F80-A1D3E6C5B720";
    }
}
